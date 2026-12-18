using Dapper;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.Infrastructure.Data;

public sealed class SqliteLibraryRepository : ILibraryRepository
{
    private const string TrackColumns = """
        Id, Path, FolderId, IsInLibrary, IsMissing, Title, Artist, Album, AlbumArtist, Composer, Genre, Comment,
        Year, TrackNumber, DiscNumber, Rating, DurationMs, Bitrate, SampleRate, Channels, Codec, FileSize,
        ModifiedAtUtc, AddedAtUtc, LastPlayedAtUtc, PlayCount, CoverKey
        """;

    private const string UpsertSql = """
        INSERT INTO tracks (
            Path, FolderId, IsInLibrary, IsMissing, Title, Artist, Album, AlbumArtist, Composer, Genre, Comment,
            Year, TrackNumber, DiscNumber, Rating, DurationMs, Bitrate, SampleRate, Channels, Codec, FileSize,
            ModifiedAtUtc, AddedAtUtc, LastPlayedAtUtc, PlayCount, CoverKey)
        VALUES (
            @Path, @FolderId, @IsInLibrary, @IsMissing, @Title, @Artist, @Album, @AlbumArtist, @Composer, @Genre, @Comment,
            @Year, @TrackNumber, @DiscNumber, @Rating, @DurationMs, @Bitrate, @SampleRate, @Channels, @Codec, @FileSize,
            @ModifiedAtUtc, @AddedAtUtc, @LastPlayedAtUtc, @PlayCount, @CoverKey)
        ON CONFLICT(Path) DO UPDATE SET
            FolderId = excluded.FolderId,
            IsInLibrary = excluded.IsInLibrary,
            IsMissing = excluded.IsMissing,
            Title = excluded.Title,
            Artist = excluded.Artist,
            Album = excluded.Album,
            AlbumArtist = excluded.AlbumArtist,
            Composer = excluded.Composer,
            Genre = excluded.Genre,
            Comment = excluded.Comment,
            Year = excluded.Year,
            TrackNumber = excluded.TrackNumber,
            DiscNumber = excluded.DiscNumber,
            DurationMs = excluded.DurationMs,
            Bitrate = excluded.Bitrate,
            SampleRate = excluded.SampleRate,
            Channels = excluded.Channels,
            Codec = excluded.Codec,
            FileSize = excluded.FileSize,
            ModifiedAtUtc = excluded.ModifiedAtUtc,
            CoverKey = excluded.CoverKey;
        """;

    private readonly SqliteDatabase _database;
    private readonly IAppLogger _logger;

    public SqliteLibraryRepository(SqliteDatabase database, IAppLogger logger)
    {
        _database = database;
        _logger = logger;
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        _database.InitializeAsync(cancellationToken);

    public async Task<IReadOnlyList<LibraryFolder>> GetFoldersAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<LibraryFolder>(
            "SELECT Id, Path, AddedAtUtc, LastScanAtUtc FROM library_folders ORDER BY Path;");
        return rows.ToList();
    }

    public async Task<LibraryFolder> AddFolderAsync(string path, CancellationToken cancellationToken = default)
    {
        var normalized = PathUtil.Normalize(path);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        var existing = await connection.QuerySingleOrDefaultAsync<LibraryFolder>(
            "SELECT Id, Path, AddedAtUtc, LastScanAtUtc FROM library_folders WHERE Path = @normalized;",
            new { normalized });
        if (existing is not null)
        {
            return existing;
        }

        var addedAt = DateTime.UtcNow;
        var id = await connection.ExecuteScalarAsync<long>("""
            INSERT INTO library_folders (Path, AddedAtUtc) VALUES (@normalized, @addedAt);
            SELECT last_insert_rowid();
            """, new { normalized, addedAt });

        _logger.Info($"Library folder added: {normalized}");
        return new LibraryFolder { Id = id, Path = normalized, AddedAtUtc = addedAt };
    }

    public async Task RemoveFolderAsync(long folderId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM library_folders WHERE Id = @folderId;",
            new { folderId },
            transaction,
            cancellationToken: cancellationToken));
        // Tracks stay in the DB as "not in library" so playlists referencing them keep working.
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE tracks SET IsInLibrary = 0, FolderId = NULL WHERE FolderId = @folderId;",
            new { folderId },
            transaction,
            cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        _logger.Info($"Library folder removed: {folderId}");
    }

    public async Task<IReadOnlyList<Track>> GetLibraryTracksAsync(long? folderId = null, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        var sql = $"""
            SELECT {TrackColumns} FROM tracks
            WHERE IsInLibrary = 1 AND IsMissing = 0
            {(folderId.HasValue ? "AND FolderId = @folderId" : string.Empty)}
            ORDER BY AlbumArtist COLLATE NOCASE, Album COLLATE NOCASE, DiscNumber, TrackNumber, Title COLLATE NOCASE;
            """;
        var rows = await connection.QueryAsync<Track>(sql, new { folderId });
        return rows.ToList();
    }

    public async Task<int> GetLibraryTrackCountAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM tracks WHERE IsInLibrary = 1 AND IsMissing = 0;");
    }

    public async Task<int> GetIncompleteTrackCountAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM tracks WHERE FolderId IS NOT NULL AND IsMissing = 0 AND DurationMs <= 0;");
    }

    public async Task<IReadOnlyList<Track>> GetTracksInFolderAsync(string folderPath, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        var folderId = await GetFolderIdAsync(connection, PathUtil.Normalize(folderPath));
        var rows = await connection.QueryAsync<Track>(
            $"SELECT {TrackColumns} FROM tracks WHERE FolderId = @folderId;", new { folderId });
        return rows.ToList();
    }

    public async Task<IReadOnlyList<Track>> GetTracksInDirectoryAsync(string directoryPath, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        var (prefixStart, prefixEnd) = GetDirectoryRangeBounds(directoryPath);
        var rows = await connection.QueryAsync<Track>(new CommandDefinition(
            $"SELECT {TrackColumns} FROM tracks WHERE FolderId IS NOT NULL AND Path >= @prefixStart AND Path < @prefixEnd;",
            new { prefixStart, prefixEnd },
            cancellationToken: cancellationToken));
        return rows.ToList();
    }

    public async Task<IReadOnlyList<TrackState>> GetTrackStatesAsync(long? folderId = null, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        var sql = """
            SELECT Path, ModifiedAtUtc, FileSize, IsMissing, DurationMs FROM tracks
            WHERE FolderId IS NOT NULL
            """ + (folderId.HasValue ? " AND FolderId = @folderId" : string.Empty) + ";";
        var rows = await connection.QueryAsync<TrackState>(sql, new { folderId });
        return rows.ToList();
    }

    public async Task<Track?> GetTrackByPathAsync(string path, CancellationToken cancellationToken = default)
    {
        var normalized = PathUtil.Normalize(path);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<Track>(
            $"SELECT {TrackColumns} FROM tracks WHERE Path = @normalized;", new { normalized });
    }

    public async Task<IReadOnlyDictionary<string, Track>> GetTracksByPathsAsync(
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, Track>(StringComparer.OrdinalIgnoreCase);
        if (paths.Count == 0)
        {
            return result;
        }

        var normalizedPaths = new List<string>(paths.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (PathUtil.TryNormalize(path, out var normalized) && seen.Add(normalized))
            {
                normalizedPaths.Add(normalized);
            }
        }

        if (normalizedPaths.Count == 0)
        {
            return result;
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        foreach (var batch in normalizedPaths.Chunk(500))
        {
            var rows = await connection.QueryAsync<Track>(new CommandDefinition(
                $"SELECT {TrackColumns} FROM tracks WHERE Path IN @batch;",
                new { batch },
                cancellationToken: cancellationToken));
            foreach (var row in rows)
            {
                result[row.Path] = row;
            }
        }

        return result;
    }

    public async Task UpsertTrackAsync(Track track, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(UpsertSql, track);
        track.Id = await connection.ExecuteScalarAsync<long>(
            "SELECT Id FROM tracks WHERE Path = @Path;", new { track.Path });
    }

    public async Task UpsertTracksAsync(IReadOnlyList<Track> tracks, CancellationToken cancellationToken = default)
    {
        if (tracks.Count == 0)
        {
            return;
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var batch in tracks.Chunk(200))
        {
            await connection.ExecuteAsync(UpsertSql, batch, transaction);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task MarkTrackMissingAsync(string path, CancellationToken cancellationToken = default)
    {
        var normalized = PathUtil.Normalize(path);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(
            "UPDATE tracks SET IsMissing = 1 WHERE Path = @normalized;", new { normalized });
    }

    public async Task MarkTracksMissingAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0)
        {
            return;
        }

        var normalizedPaths = new List<string>(paths.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            var normalized = PathUtil.TryNormalize(path, out var candidate) ? candidate : path;
            if (seen.Add(normalized))
            {
                normalizedPaths.Add(normalized);
            }
        }

        if (normalizedPaths.Count == 0)
        {
            return;
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var batch in normalizedPaths.Chunk(500))
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE tracks SET IsMissing = 1 WHERE Path IN @batch;",
                new { batch }, transaction, cancellationToken: cancellationToken));
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task UpdateTrackPathAsync(string oldPath, string newPath, long? folderId,
        CancellationToken cancellationToken = default)
    {
        var oldNormalized = PathUtil.Normalize(oldPath);
        var newNormalized = PathUtil.Normalize(newPath);
        if (string.Equals(oldNormalized, newNormalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // 新路径可能已经有旧的缓存行（例如移动前恰好被扫描过），先删除以免撞上 Path 唯一约束。
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM tracks WHERE Path = @newNormalized AND Path <> @oldNormalized;",
            new { newNormalized, oldNormalized }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE tracks
            SET Path = @newNormalized, FolderId = @folderId, IsInLibrary = @isInLibrary, IsMissing = 0
            WHERE Path = @oldNormalized;
            """,
            new { newNormalized, oldNormalized, folderId, isInLibrary = folderId.HasValue ? 1 : 0 },
            transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE playlist_items SET TrackPath = @newNormalized WHERE TrackPath = @oldNormalized;",
            new { newNormalized, oldNormalized }, transaction, cancellationToken: cancellationToken));
        // ADR-034：同步迁移 BPM 缓存路径；仅当源路径存在缓存时才替换目标路径旧行，避免空源冲掉目标。
        await connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM track_bpm_cache
            WHERE Path = @newNormalized AND Path <> @oldNormalized
              AND EXISTS (SELECT 1 FROM track_bpm_cache WHERE Path = @oldNormalized);
            UPDATE track_bpm_cache SET Path = @newNormalized WHERE Path = @oldNormalized;
            """,
            new { newNormalized, oldNormalized }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        _logger.Debug($"Track path updated {oldNormalized} -> {newNormalized} (folderId={(folderId?.ToString() ?? "null")})");
    }

    public async Task MarkTracksMissingUnderFolderAsync(string folderPath, CancellationToken cancellationToken = default)
    {
        var (prefixStart, prefixEnd) = GetDirectoryRangeBounds(folderPath);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE tracks SET IsMissing = 1 WHERE IsInLibrary = 1 AND Path >= @prefixStart AND Path < @prefixEnd;",
            new { prefixStart, prefixEnd },
            cancellationToken: cancellationToken));
    }

    public async Task UpdateFolderScanTimeAsync(long folderId, DateTime scannedAtUtc, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(
            "UPDATE library_folders SET LastScanAtUtc = @scannedAtUtc WHERE Id = @folderId;",
            new { folderId, scannedAtUtc });
    }

    public async Task RecordPlaybackAsync(string path, CancellationToken cancellationToken = default)
    {
        var normalized = PathUtil.Normalize(path);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(
            "UPDATE tracks SET PlayCount = PlayCount + 1, LastPlayedAtUtc = @now WHERE Path = @normalized;",
            new { normalized, now = DateTime.UtcNow });
    }

    public async Task<IReadOnlyDictionary<long, int>> GetFolderTrackCountsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<(long FolderId, int Count)>("""
            SELECT FolderId, COUNT(*) FROM tracks
            WHERE FolderId IS NOT NULL AND IsInLibrary = 1 AND IsMissing = 0
            GROUP BY FolderId;
            """);
        return rows.ToDictionary(r => r.FolderId, r => r.Count);
    }

    /// <summary>
    /// 标签编辑补全候选的列映射。列名是内部常量，不来自用户输入，因此可以安全地拼进 SQL。
    /// </summary>
    private static readonly (string FieldKey, string Column)[] SuggestionColumns =
    [
        (TagFieldKeys.Artist, "Artist"),
        (TagFieldKeys.AlbumArtist, "AlbumArtist"),
        (TagFieldKeys.Composer, "Composer"),
        (TagFieldKeys.Genre, "Genre")
    ];

    public async Task<TagSuggestionValues> GetTagSuggestionValuesAsync(
        int limitPerField = TagSuggestionValues.DefaultLimit,
        CancellationToken cancellationToken = default)
    {
        // 限制上限防止调用方误传巨大值；每字段的 DISTINCT 值可能很多，但只取频率最高的前 N 个。
        limitPerField = Math.Clamp(limitPerField, 1, 10000);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        var byField = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fieldKey, column) in SuggestionColumns)
        {
            // TRIM 让前后空格不同的缓存值合并；GROUP BY + COUNT(*) 让常用值排在前面，
            // 配合 LIMIT 把读取量限制在常数级，且不需要为这几个字段新增索引（避免拖慢扫描写入）。
            var rows = await connection.QueryAsync<string>(new CommandDefinition($"""
                SELECT TRIM({column}) AS Value
                FROM tracks
                WHERE IsInLibrary = 1 AND IsMissing = 0
                  AND {column} IS NOT NULL AND TRIM({column}) <> ''
                GROUP BY TRIM({column})
                ORDER BY COUNT(*) DESC, TRIM({column}) COLLATE NOCASE
                LIMIT @limit;
                """, new { limit = limitPerField }, cancellationToken: cancellationToken));
            byField[fieldKey] = rows.ToList();
        }

        return new TagSuggestionValues(byField);
    }

    public async Task<int> PurgeMissingTracksAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var removed = await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM tracks WHERE IsMissing = 1;",
            transaction: transaction,
            cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        if (removed > 0)
        {
            _logger.Info($"Purged {removed} missing track(s) from library cache.");
        }

        return removed;
    }

    private static (string Start, string End) GetDirectoryRangeBounds(string directoryPath)
    {
        // '\\' (0x5C = 92) 与 ']' (0x5D = 93) 在 ASCII 与 SQLite COLLATE NOCASE 中严格相邻，
        // 区间 [dir + "\\", dir + "]") 精确匹配该目录下的所有路径并可直接命中 Path 唯一索引。
        var normalized = NormalizeDirectory(directoryPath);
        return (normalized + "\\", normalized + "]");
    }

    private static string NormalizeDirectory(string path) =>
        PathUtil.Normalize(path)
            .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);

    private static async Task<long> GetFolderIdAsync(System.Data.Common.DbConnection connection, string path)
    {
        return await SqlMapper.ExecuteScalarAsync<long?>(
            connection, "SELECT Id FROM library_folders WHERE Path = @path;", new { path }) ?? 0;
    }
}
