using System.Text.Json;
using Dapper;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.Infrastructure.Data;

/// <summary>
/// SQLite <c>track_chord_cache</c> 表仓储（ADR-039 §7，schema v9）：
/// 持久化自动和弦、局部调性、强拍小节线与受保护的用户手动主调校准 <c>ManualKeyOverride</c>。
/// </summary>
public sealed class SqliteChordCache : IChordCache
{
    private readonly SqliteDatabase _database;
    private readonly IAppLogger _logger;

    public SqliteChordCache(SqliteDatabase database, IAppLogger logger)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<ChordCacheEntry?> TryGetAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (!PathUtil.TryNormalize(filePath, out var normalized))
        {
            return null;
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var row = await connection.QuerySingleOrDefaultAsync<ChordCacheRow>(new CommandDefinition("""
            SELECT Path, FileSize, ModifiedAtUtc, DurationMs, EngineId, EngineVersion,
                   ChordsJson, KeySegmentsJson, DownbeatsJson, SectionsJson, ManualKeyOverride, UpdatedAtUtc
            FROM track_chord_cache
            WHERE Path = @normalized;
            """, new { normalized }, cancellationToken: cancellationToken)).ConfigureAwait(false);

        return row?.ToEntry();
    }

    public async Task SaveAnalysisAsync(ChordCacheEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var normalized = PathUtil.Normalize(entry.Path);
        var chordsJson = JsonSerializer.Serialize(entry.Chords ?? [], JsonDefaults.Options);
        var keysJson = JsonSerializer.Serialize(entry.KeySegments ?? [], JsonDefaults.Options);
        var downbeatsJson = entry.Downbeats is { Count: > 0 }
            ? JsonSerializer.Serialize(entry.Downbeats, JsonDefaults.Options)
            : null;
        var sectionsJson = entry.Sections is { Count: > 0 }
            ? JsonSerializer.Serialize(entry.Sections, JsonDefaults.Options)
            : null;
        var updatedAt = entry.UpdatedAtUtc == default ? DateTime.UtcNow : entry.UpdatedAtUtc;

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO track_chord_cache (
                Path, FileSize, ModifiedAtUtc, DurationMs, EngineId, EngineVersion,
                ChordsJson, KeySegmentsJson, DownbeatsJson, SectionsJson, ManualKeyOverride, UpdatedAtUtc)
            VALUES (
                @Path, @FileSize, @ModifiedAtUtc, @DurationMs, @EngineId, @EngineVersion,
                @ChordsJson, @KeySegmentsJson, @DownbeatsJson, @SectionsJson, @ManualKeyOverride, @UpdatedAtUtc)
            ON CONFLICT(Path) DO UPDATE SET
                FileSize = excluded.FileSize,
                ModifiedAtUtc = excluded.ModifiedAtUtc,
                DurationMs = excluded.DurationMs,
                EngineId = excluded.EngineId,
                EngineVersion = excluded.EngineVersion,
                ChordsJson = excluded.ChordsJson,
                KeySegmentsJson = excluded.KeySegmentsJson,
                DownbeatsJson = excluded.DownbeatsJson,
                SectionsJson = excluded.SectionsJson,
                UpdatedAtUtc = excluded.UpdatedAtUtc;
            """, new
        {
            Path = normalized,
            entry.FileSize,
            entry.ModifiedAtUtc,
            entry.DurationMs,
            EngineId = entry.EngineId ?? string.Empty,
            entry.EngineVersion,
            ChordsJson = chordsJson,
            KeySegmentsJson = keysJson,
            DownbeatsJson = downbeatsJson,
            SectionsJson = sectionsJson,
            entry.ManualKeyOverride,
            UpdatedAtUtc = updatedAt
        }, cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task SaveManualKeyAsync(
        string filePath,
        long fileSize,
        DateTime modifiedAtUtc,
        long durationMs,
        string? manualKeyOverride,
        CancellationToken cancellationToken = default)
    {
        var normalized = PathUtil.Normalize(filePath);
        var cleanedKey = string.IsNullOrWhiteSpace(manualKeyOverride) ? null : manualKeyOverride.Trim();
        var now = DateTime.UtcNow;

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        if (cleanedKey is null)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE track_chord_cache
                SET ManualKeyOverride = NULL, UpdatedAtUtc = @now
                WHERE Path = @normalized;
                DELETE FROM track_chord_cache
                WHERE Path = @normalized AND ChordsJson IS NULL AND ManualKeyOverride IS NULL;
                """, new { normalized, now }, tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
        }
        else
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO track_chord_cache (
                    Path, FileSize, ModifiedAtUtc, DurationMs, EngineId, EngineVersion,
                    ManualKeyOverride, UpdatedAtUtc)
                VALUES (
                    @Path, @FileSize, @ModifiedAtUtc, @DurationMs, '', 0,
                    @ManualKeyOverride, @UpdatedAtUtc)
                ON CONFLICT(Path) DO UPDATE SET
                    FileSize = CASE WHEN excluded.FileSize > 0 THEN excluded.FileSize ELSE FileSize END,
                    ModifiedAtUtc = excluded.ModifiedAtUtc,
                    DurationMs = CASE WHEN excluded.DurationMs > 0 THEN excluded.DurationMs ELSE DurationMs END,
                    ManualKeyOverride = excluded.ManualKeyOverride,
                    UpdatedAtUtc = excluded.UpdatedAtUtc;
                """, new
            {
                Path = normalized,
                FileSize = fileSize,
                ModifiedAtUtc = modifiedAtUtc,
                DurationMs = durationMs,
                ManualKeyOverride = cleanedKey,
                UpdatedAtUtc = now
            }, tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateFileStampAsync(
        string filePath,
        long fileSize,
        DateTime modifiedAtUtc,
        long durationMs,
        CancellationToken cancellationToken = default)
    {
        if (!PathUtil.TryNormalize(filePath, out var normalized))
        {
            return;
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE track_chord_cache
            SET FileSize = @fileSize,
                ModifiedAtUtc = @modifiedAtUtc,
                DurationMs = CASE WHEN @durationMs > 0 THEN @durationMs ELSE DurationMs END,
                UpdatedAtUtc = @now
            WHERE Path = @normalized;
            """, new { normalized, fileSize, modifiedAtUtc, durationMs, now = DateTime.UtcNow },
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task MovePathAsync(string oldPath, string newPath, CancellationToken cancellationToken = default)
    {
        if (!PathUtil.TryNormalize(oldPath, out var oldNormalized) ||
            !PathUtil.TryNormalize(newPath, out var newNormalized) ||
            string.Equals(oldNormalized, newNormalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM track_chord_cache
            WHERE Path = @newNormalized AND Path <> @oldNormalized
              AND EXISTS (SELECT 1 FROM track_chord_cache WHERE Path = @oldNormalized);
            UPDATE track_chord_cache SET Path = @newNormalized WHERE Path = @oldNormalized;
            """, new { oldNormalized, newNormalized }, tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeletePathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0)
        {
            return;
        }

        var normalized = paths
            .Select(p => PathUtil.TryNormalize(p, out var n) ? n : null)
            .Where(n => n is not null)
            .Select(n => n!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalized.Count == 0)
        {
            return;
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var batch in normalized.Chunk(200))
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM track_chord_cache WHERE Path IN @batch;",
                new { batch }, tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> ClearAnalysisAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var count = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM track_chord_cache WHERE ChordsJson IS NOT NULL;",
            transaction: tx, cancellationToken: cancellationToken)).ConfigureAwait(false);

        if (count > 0)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                DELETE FROM track_chord_cache WHERE ManualKeyOverride IS NULL;
                UPDATE track_chord_cache
                SET EngineId = '',
                    EngineVersion = 0,
                    ChordsJson = NULL,
                    KeySegmentsJson = NULL,
                    DownbeatsJson = NULL,
                    SectionsJson = NULL,
                    UpdatedAtUtc = @now
                WHERE ManualKeyOverride IS NOT NULL AND ChordsJson IS NOT NULL;
                """, new { now = DateTime.UtcNow }, tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        _logger.Info($"Cleared chord analysis cache: cleared={count} (manual key overrides preserved).");
        return count;
    }

    public async Task TouchAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (!PathUtil.TryNormalize(filePath, out var normalized))
        {
            return;
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE track_chord_cache SET UpdatedAtUtc = @now WHERE Path = @normalized;",
            new { normalized, now = DateTime.UtcNow },
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task<int> TrimAnalysisAsync(int maxAnalyzedEntries, CancellationToken cancellationToken = default)
    {
        if (maxAnalyzedEntries <= 0)
        {
            return 0;
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var analyzedCount = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM track_chord_cache WHERE ChordsJson IS NOT NULL;",
            transaction: tx, cancellationToken: cancellationToken)).ConfigureAwait(false);

        var excess = analyzedCount - maxAnalyzedEntries;
        if (excess <= 0)
        {
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        var victimPaths = (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT Path
            FROM track_chord_cache
            WHERE ChordsJson IS NOT NULL
            ORDER BY UpdatedAtUtc ASC
            LIMIT @excess;
            """, new { excess }, tx, cancellationToken: cancellationToken)).ConfigureAwait(false)).ToList();

        if (victimPaths.Count > 0)
        {
            var now = DateTime.UtcNow;
            foreach (var batch in victimPaths.Chunk(200))
            {
                await connection.ExecuteAsync(new CommandDefinition("""
                    DELETE FROM track_chord_cache
                    WHERE Path IN @batch AND ManualKeyOverride IS NULL;
                    UPDATE track_chord_cache
                    SET EngineId = '',
                        EngineVersion = 0,
                        ChordsJson = NULL,
                        KeySegmentsJson = NULL,
                        DownbeatsJson = NULL,
                        SectionsJson = NULL,
                        UpdatedAtUtc = @now
                    WHERE Path IN @batch AND ManualKeyOverride IS NOT NULL;
                    """, new { batch, now }, tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
            }
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (victimPaths.Count > 0)
        {
            _logger.Info($"Chord analysis cache trimmed: evicted={victimPaths.Count}, limit={maxAnalyzedEntries} (manual key overrides preserved).");
        }

        return victimPaths.Count;
    }

    public async Task<ChordCacheStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var stats = await connection.QuerySingleAsync<(int Total, int Analyzed, int ManualKey)>(new CommandDefinition("""
            SELECT
                COUNT(*) AS Total,
                SUM(CASE WHEN ChordsJson IS NOT NULL THEN 1 ELSE 0 END) AS Analyzed,
                SUM(CASE WHEN ManualKeyOverride IS NOT NULL THEN 1 ELSE 0 END) AS ManualKey
            FROM track_chord_cache;
            """, cancellationToken: cancellationToken)).ConfigureAwait(false);
        return new ChordCacheStats(stats.Total, stats.Analyzed, stats.ManualKey);
    }

    private sealed class ChordCacheRow
    {
        public string Path { get; set; } = string.Empty;
        public long FileSize { get; set; }
        public DateTime ModifiedAtUtc { get; set; }
        public long DurationMs { get; set; }
        public string EngineId { get; set; } = string.Empty;
        public int EngineVersion { get; set; }
        public string? ChordsJson { get; set; }
        public string? KeySegmentsJson { get; set; }
        public string? DownbeatsJson { get; set; }
        public string? SectionsJson { get; set; }
        public string? ManualKeyOverride { get; set; }
        public DateTime UpdatedAtUtc { get; set; }

        public ChordCacheEntry ToEntry()
        {
            return new ChordCacheEntry
            {
                Path = Path,
                FileSize = FileSize,
                ModifiedAtUtc = ModifiedAtUtc,
                DurationMs = DurationMs,
                EngineId = EngineId ?? string.Empty,
                EngineVersion = EngineVersion,
                Chords = DeserializeList<ChordEvent>(ChordsJson),
                KeySegments = DeserializeList<KeySegment>(KeySegmentsJson),
                Downbeats = DeserializeList<DownbeatMarker>(DownbeatsJson),
                Sections = DeserializeList<StructureSegment>(SectionsJson),
                ManualKeyOverride = string.IsNullOrWhiteSpace(ManualKeyOverride) ? null : ManualKeyOverride.Trim(),
                UpdatedAtUtc = UpdatedAtUtc
            };
        }

        private static IReadOnlyList<T> DeserializeList<T>(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return [];
            }

            try
            {
                return JsonSerializer.Deserialize<List<T>>(json, JsonDefaults.Options) ?? [];
            }
            catch
            {
                return [];
            }
        }
    }
}
