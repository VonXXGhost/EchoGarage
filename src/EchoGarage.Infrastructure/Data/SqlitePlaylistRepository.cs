using Dapper;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using Microsoft.Data.Sqlite;

namespace EchoGarage.Infrastructure.Data;

public sealed class SqlitePlaylistRepository : IPlaylistRepository
{
    private const string PlaylistColumns = """
        Id, Name, Kind, IsDefault, SortOrder, SmartRulesJson, ViewLayoutJson, CreatedAtUtc, UpdatedAtUtc
        """;

    private const string SnapshotTrackColumns = """
        COALESCE(t.Id, 0) AS Id, t.FolderId,
        i.Id AS PlaylistItemId, i.TrackPath AS Path,
        CASE WHEN t.Id IS NULL THEN 0 ELSE t.IsInLibrary END AS IsInLibrary,
        CASE WHEN t.Id IS NULL THEN 1 ELSE t.IsMissing END AS IsMissing,
        COALESCE(NULLIF(t.Title, ''), i.TitleSnapshot) AS Title,
        COALESCE(NULLIF(t.Artist, ''), i.ArtistSnapshot) AS Artist,
        COALESCE(NULLIF(t.Album, ''), i.AlbumSnapshot) AS Album,
        COALESCE(t.AlbumArtist, '') AS AlbumArtist,
        COALESCE(t.Composer, '') AS Composer,
        COALESCE(t.Genre, '') AS Genre,
        COALESCE(t.Comment, '') AS Comment,
        t.Year AS Year,
        COALESCE(t.TrackNumber, 0) AS TrackNumber,
        COALESCE(t.DiscNumber, 0) AS DiscNumber,
        COALESCE(t.Rating, 0) AS Rating,
        CASE WHEN t.DurationMs IS NULL OR t.DurationMs = 0 THEN i.DurationMsSnapshot ELSE t.DurationMs END AS DurationMs,
        COALESCE(t.Bitrate, 0) AS Bitrate,
        COALESCE(t.SampleRate, 0) AS SampleRate,
        COALESCE(t.Channels, 0) AS Channels,
        COALESCE(t.Codec, '') AS Codec,
        COALESCE(t.FileSize, 0) AS FileSize,
        COALESCE(t.ModifiedAtUtc, '0001-01-01T00:00:00.0000000Z') AS ModifiedAtUtc,
        i.AddedAtUtc AS AddedAtUtc,
        t.LastPlayedAtUtc AS LastPlayedAtUtc,
        COALESCE(t.PlayCount, 0) AS PlayCount,
        COALESCE(t.CoverKey, i.CoverKeySnapshot) AS CoverKey
        """;

    private const string LibraryTrackColumns = """
        Id, Path, FolderId, IsInLibrary, IsMissing, Title, Artist, Album, AlbumArtist, Composer, Genre, Comment,
        Year, TrackNumber, DiscNumber, Rating, DurationMs, Bitrate, SampleRate, Channels, Codec, FileSize,
        ModifiedAtUtc, AddedAtUtc, LastPlayedAtUtc, PlayCount, CoverKey
        """;

    private readonly SqliteDatabase _database;
    private readonly IAppLogger _logger;
    private readonly Func<string, bool> _pathExists;

    public SqlitePlaylistRepository(
        SqliteDatabase database,
        IAppLogger logger,
        IMediaResolver? mediaResolver = null)
    {
        _database = database;
        _logger = logger;
        _pathExists = mediaResolver is not null ? mediaResolver.Exists : File.Exists;
    }

    public async Task EnsureDefaultsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await EnsureDefaultPlaylistAsync(connection, cancellationToken);
    }

    public async Task<IReadOnlyList<Playlist>> GetPlaylistsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<Playlist>(
            $"SELECT {PlaylistColumns} FROM playlists ORDER BY IsDefault DESC, SortOrder, Name COLLATE NOCASE;");
        return rows.ToList();
    }

    public async Task<Playlist?> GetDefaultPlaylistAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<Playlist>(
            $"SELECT {PlaylistColumns} FROM playlists WHERE IsDefault = 1 LIMIT 1;");
    }

    public async Task<Playlist> CreatePlaylistAsync(string name, PlaylistKind kind,
        SmartPlaylistDefinition? definition, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        var nextOrder = await connection.ExecuteScalarAsync<int>(
            "SELECT COALESCE(MAX(SortOrder), 0) + 1 FROM playlists;");
        var id = await connection.ExecuteScalarAsync<long>("""
            INSERT INTO playlists (Name, Kind, IsDefault, SortOrder, SmartRulesJson, ViewLayoutJson, CreatedAtUtc, UpdatedAtUtc)
            VALUES (@name, @kind, 0, @nextOrder, @rules, NULL, @now, @now);
            SELECT last_insert_rowid();
            """, new
        {
            name = name.Trim(),
            kind = kind.ToString(),
            nextOrder,
            rules = kind == PlaylistKind.Smart ? ViewLayoutFactory.SerializeSmart(definition ?? new SmartPlaylistDefinition()) : null,
            now = DateTime.UtcNow
        });

        _logger.Info($"Playlist created: {name} ({kind})");
        return new Playlist
        {
            Id = id,
            Name = name.Trim(),
            Kind = kind,
            SortOrder = nextOrder,
            SmartRulesJson = kind == PlaylistKind.Smart ? ViewLayoutFactory.SerializeSmart(definition ?? new SmartPlaylistDefinition()) : null,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };
    }

    public async Task UpdatePlaylistOrderAsync(IReadOnlyList<long> orderedPlaylistIds,
        CancellationToken cancellationToken = default)
    {
        if (orderedPlaylistIds.Count == 0)
        {
            return;
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var now = DateTime.UtcNow;
        // 一条 UPDATE 只影响一行，循环放在同一个事务里：中途失败会整体回滚，不会留下半套顺序。
        // 默认播放列表固定排最前（GetPlaylistsAsync 的 IsDefault DESC），它的 SortOrder 保持 0 不变，
        // 因此序号只在真正更新了非默认行时递增，保证非默认列表的 SortOrder 始终是连续的 1..N。
        var sortOrder = 1;
        foreach (var playlistId in orderedPlaylistIds)
        {
            var affected = await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE playlists SET SortOrder = @sortOrder, UpdatedAtUtc = @now WHERE Id = @playlistId AND IsDefault = 0;",
                new { playlistId, sortOrder, now },
                transaction, cancellationToken: cancellationToken));
            if (affected > 0)
            {
                sortOrder++;
            }
        }

        await transaction.CommitAsync(cancellationToken);
        _logger.Debug($"Playlist order updated: {orderedPlaylistIds.Count} id(s).");
    }

    public async Task RenamePlaylistAsync(long playlistId, string name, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(
            "UPDATE playlists SET Name = @name, UpdatedAtUtc = @now WHERE Id = @playlistId;",
            new { playlistId, name = name.Trim(), now = DateTime.UtcNow });
    }

    public async Task DeletePlaylistAsync(long playlistId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync("DELETE FROM playlists WHERE Id = @playlistId AND IsDefault = 0;", new { playlistId });
        _logger.Info($"Playlist deleted: {playlistId}");
    }

    public async Task UpdatePlaylistLayoutAsync(long playlistId, string layoutJson, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(
            "UPDATE playlists SET ViewLayoutJson = @layoutJson, UpdatedAtUtc = @now WHERE Id = @playlistId;",
            new { playlistId, layoutJson, now = DateTime.UtcNow });
    }

    public async Task UpdatePlaylistRulesAsync(long playlistId, SmartPlaylistDefinition definition,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(
            "UPDATE playlists SET SmartRulesJson = @rules, UpdatedAtUtc = @now WHERE Id = @playlistId;",
            new { playlistId, rules = ViewLayoutFactory.SerializeSmart(definition), now = DateTime.UtcNow });
    }

    public async Task<IReadOnlyList<Track>> GetPlaylistTracksAsync(Playlist playlist, CancellationToken cancellationToken = default)
    {
        if (playlist.IsSmart)
        {
            await using var smartConnection = await _database.OpenConnectionAsync(registerSmartFunctions: true, cancellationToken);
            var query = SmartQueryBuilder.Build(playlist.GetSmartDefinition());
            await using var smartCmd = smartConnection.CreateCommand();
            smartCmd.CommandText = $"""
                SELECT {LibraryTrackColumns} FROM tracks t
                WHERE {query.WhereSql}
                ORDER BY t.AlbumArtist COLLATE NOCASE, t.Album COLLATE NOCASE, t.DiscNumber, t.TrackNumber, t.Title COLLATE NOCASE;
                """;
            foreach (var (name, value) in query.Parameters)
            {
                smartCmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }

            return await SqliteTrackReader.ReadLibraryTracksAsync(smartCmd, cancellationToken, initialCapacity: 256);
        }

        await using var connection = await _database.OpenConnectionAsync(registerSmartFunctions: false, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {SnapshotTrackColumns}
            FROM playlist_items i
            LEFT JOIN tracks t ON t.Path = i.TrackPath
            WHERE i.PlaylistId = @playlistId
            ORDER BY i.Position;
            """;
        command.Parameters.AddWithValue("@playlistId", playlist.Id);
        return await SqliteTrackReader.ReadSnapshotTracksAsync(command, cancellationToken, initialCapacity: 128);
    }

    public async Task<IReadOnlyList<string>> GetPlaylistItemPathsAsync(long playlistId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT TrackPath FROM playlist_items WHERE PlaylistId = @playlistId;",
            new { playlistId }, cancellationToken: cancellationToken));
        return rows.ToList();
    }

    public async Task<int> AddPlaylistItemsAsync(long playlistId, IReadOnlyList<Track> tracks,
        bool skipExisting = false, CancellationToken cancellationToken = default)
    {
        if (tracks.Count == 0)
        {
            return 0;
        }

        await using var connection = await _database.OpenConnectionAsync(registerSmartFunctions: false, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        IReadOnlyList<Track> toInsert = tracks;
        if (skipExisting)
        {
            var existingPaths = (await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT TrackPath FROM playlist_items WHERE PlaylistId = @playlistId;",
                new { playlistId }, transaction, cancellationToken: cancellationToken))).ToList();
            toInsert = PlaylistImportFilter.FilterNewTracks(tracks, existingPaths);
            if (toInsert.Count == 0)
            {
                return 0;
            }
        }

        var position = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COALESCE(MAX(Position), 0) FROM playlist_items WHERE PlaylistId = @playlistId;",
            new { playlistId }, transaction, cancellationToken: cancellationToken));
        var now = DateTime.UtcNow;
        var nowText = SqliteTrackReader.FormatUtcDateTime(now);

        await using (var insertCmd = connection.CreateCommand())
        {
            insertCmd.Transaction = (SqliteTransaction)transaction;
            insertCmd.CommandText = """
                INSERT INTO playlist_items (
                    PlaylistId, TrackPath, Position, TitleSnapshot, ArtistSnapshot, AlbumSnapshot,
                    DurationMsSnapshot, CoverKeySnapshot, AddedAtUtc)
                VALUES (@playlistId, @path, @position, @title, @artist, @album, @duration, @coverKey, @now);
                """;
            var pPlaylistId = insertCmd.Parameters.Add("@playlistId", SqliteType.Integer);
            var pPath = insertCmd.Parameters.Add("@path", SqliteType.Text);
            var pPosition = insertCmd.Parameters.Add("@position", SqliteType.Integer);
            var pTitle = insertCmd.Parameters.Add("@title", SqliteType.Text);
            var pArtist = insertCmd.Parameters.Add("@artist", SqliteType.Text);
            var pAlbum = insertCmd.Parameters.Add("@album", SqliteType.Text);
            var pDuration = insertCmd.Parameters.Add("@duration", SqliteType.Integer);
            var pCoverKey = insertCmd.Parameters.Add("@coverKey", SqliteType.Text);
            var pNow = insertCmd.Parameters.Add("@now", SqliteType.Text);
            pPlaylistId.Value = playlistId;
            pNow.Value = nowText;
            insertCmd.Prepare();

            foreach (var track in toInsert)
            {
                position++;
                pPath.Value = PathUtil.TryNormalize(track.Path, out var normalized) ? normalized : track.Path;
                pPosition.Value = position;
                pTitle.Value = track.DisplayTitle;
                pArtist.Value = track.Artist;
                pAlbum.Value = track.Album;
                pDuration.Value = track.DurationMs;
                pCoverKey.Value = (object?)track.CoverKey ?? DBNull.Value;
                await insertCmd.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE playlists SET UpdatedAtUtc = @now WHERE Id = @playlistId;",
            new { playlistId, now }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return toInsert.Count;
    }

    public async Task RemovePlaylistItemsAsync(IReadOnlyList<long> playlistItemIds, CancellationToken cancellationToken = default)
    {
        if (playlistItemIds.Count == 0)
        {
            return;
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var batch in playlistItemIds.Chunk(500))
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM playlist_items WHERE Id IN @batch;",
                new { batch }, transaction, cancellationToken: cancellationToken));
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<int> RemovePlaylistItemsByPathAsync(IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0)
        {
            return 0;
        }

        // 与 UpdateTrackPathAsync 一致：先规范化成完整路径（分隔符 / 相对路径 / 引号），
        // 单个坏路径不能让整批播放列表清理失败，因此用 TryNormalize 跳过而不是抛异常。
        var normalized = new List<string>(paths.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (PathUtil.TryNormalize(path, out var candidate) && seen.Add(candidate))
            {
                normalized.Add(candidate);
            }
        }

        if (normalized.Count == 0)
        {
            return 0;
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // playlist_items.TrackPath 在建表时就是 COLLATE NOCASE（SqliteDatabase v1），这里显式写出来，
        // 保证磁盘路径大小写不同也能命中；整个删除放在一个事务里，要么全删要么不动。
        var removed = 0;
        foreach (var batch in normalized.Chunk(500))
        {
            removed += await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM playlist_items WHERE TrackPath COLLATE NOCASE IN @batch;",
                new { batch }, transaction, cancellationToken: cancellationToken));
        }

        await transaction.CommitAsync(cancellationToken);

        if (removed > 0)
        {
            _logger.Debug($"Removed {removed} playlist item(s) for {normalized.Count} deleted path(s).");
        }

        return removed;
    }

    public async Task ClearPlaylistAsync(long playlistId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync("DELETE FROM playlist_items WHERE PlaylistId = @playlistId;", new { playlistId });
    }

    public async Task<IReadOnlyDictionary<long, int>> GetPlaylistCountsAsync(IReadOnlyList<Playlist> playlists,
        CancellationToken cancellationToken = default)
    {
        var counts = new Dictionary<long, int>();
        if (playlists.Count == 0)
        {
            return counts;
        }

        var smartPlaylists = playlists.Where(p => p.IsSmart).ToList();
        await using var connection = await _database.OpenConnectionAsync(
            registerSmartFunctions: smartPlaylists.Count > 0,
            cancellationToken);
        var normalIds = playlists.Where(p => !p.IsSmart).Select(p => p.Id).ToList();
        if (normalIds.Count > 0)
        {
            foreach (var batch in normalIds.Chunk(500))
            {
                var rows = await connection.QueryAsync<(long PlaylistId, int Count)>(new CommandDefinition("""
                    SELECT PlaylistId, COUNT(*) FROM playlist_items
                    WHERE PlaylistId IN @batch GROUP BY PlaylistId;
                    """, new { batch }, cancellationToken: cancellationToken));
                foreach (var row in rows)
                {
                    counts[row.PlaylistId] = row.Count;
                }
            }
        }

        if (smartPlaylists.Count > 0)
        {
            await CountSmartPlaylistsAsync(connection, smartPlaylists, counts, cancellationToken);
        }

        return counts;
    }

    private const string SmartBaseClause = "t.IsInLibrary = 1 AND t.IsMissing = 0";
    private const string SmartBasePrefix = SmartBaseClause + " AND ";
    private const int SmartCountBatchMaxPlaylists = 50;
    private const int SmartCountBatchMaxParameters = 400;

    private async Task CountSmartPlaylistsAsync(
        SqliteConnection connection,
        List<Playlist> smartPlaylists,
        Dictionary<long, int> counts,
        CancellationToken cancellationToken)
    {
        var prepared = new List<(Playlist Playlist, SmartQuery Query)>(smartPlaylists.Count);
        foreach (var smart in smartPlaylists)
        {
            prepared.Add((smart, SmartQueryBuilder.Build(smart.GetSmartDefinition())));
        }

        var batch = new List<(Playlist Playlist, SmartQuery Query)>(Math.Min(prepared.Count, SmartCountBatchMaxPlaylists));
        var batchParameters = 0;

        foreach (var item in prepared)
        {
            var paramCount = item.Query.Parameters.Count;
            if (batch.Count > 0 &&
                (batch.Count >= SmartCountBatchMaxPlaylists || batchParameters + paramCount > SmartCountBatchMaxParameters))
            {
                await ExecuteSmartCountBatchAsync(connection, batch, counts, cancellationToken);
                batch.Clear();
                batchParameters = 0;
            }

            batch.Add(item);
            batchParameters += paramCount;
        }

        if (batch.Count > 0)
        {
            await ExecuteSmartCountBatchAsync(connection, batch, counts, cancellationToken);
        }
    }

    private async Task ExecuteSmartCountBatchAsync(
        SqliteConnection connection,
        List<(Playlist Playlist, SmartQuery Query)> batch,
        Dictionary<long, int> counts,
        CancellationToken cancellationToken)
    {
        if (batch.Count == 1)
        {
            var (playlist, query) = batch[0];
            counts[playlist.Id] = await ExecuteSingleSmartCountAsync(connection, playlist.Id, query, cancellationToken);
            return;
        }

        try
        {
            var expressions = new List<string>(batch.Count);
            var combinedParameters = new List<(string Name, object? Value)>();
            for (var i = 0; i < batch.Count; i++)
            {
                var query = batch[i].Query;
                if (string.Equals(query.WhereSql, SmartBaseClause, StringComparison.Ordinal))
                {
                    expressions.Add($"COUNT(*) AS C{i}");
                    continue;
                }

                var conditionFragment = query.WhereSql.StartsWith(SmartBasePrefix, StringComparison.Ordinal)
                    ? query.WhereSql[SmartBasePrefix.Length..]
                    : query.WhereSql;
                var rewritten = RewriteSmartParameters(conditionFragment, query.Parameters, i, combinedParameters);
                expressions.Add($"COALESCE(SUM(CASE WHEN ({rewritten}) THEN 1 ELSE 0 END), 0) AS C{i}");
            }

            var sql = $"SELECT {string.Join(", ", expressions)} FROM tracks t WHERE {SmartBaseClause};";
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in combinedParameters)
            {
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                for (var i = 0; i < batch.Count; i++)
                {
                    counts[batch[i].Playlist.Id] = reader.IsDBNull(i) ? 0 : reader.GetInt32(i);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warn($"Batch smart playlist count query failed; falling back to per-playlist queries: {ex.Message}");
            foreach (var (playlist, query) in batch)
            {
                counts[playlist.Id] = await ExecuteSingleSmartCountAsync(connection, playlist.Id, query, cancellationToken);
            }
        }
    }

    private async Task<int> ExecuteSingleSmartCountAsync(
        SqliteConnection connection,
        long playlistId,
        SmartQuery query,
        CancellationToken cancellationToken)
    {
        try
        {
            return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                $"SELECT COUNT(*) FROM tracks t WHERE {query.WhereSql};",
                new DynamicParameters(query.Parameters),
                cancellationToken: cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warn($"Smart playlist count failed for playlist {playlistId}: {ex.Message}");
            return 0;
        }
    }

    private static string RewriteSmartParameters(
        string sqlFragment,
        IReadOnlyDictionary<string, object?> sourceParameters,
        int slotIndex,
        List<(string Name, object? Value)> targetParameters)
    {
        if (sourceParameters.Count == 0)
        {
            return sqlFragment;
        }

        var rewritten = sqlFragment;
        // 按参数名长度降序替换（例如 @r10 先于 @r1），避免前缀误替换。
        foreach (var kv in sourceParameters.OrderByDescending(p => p.Key.Length))
        {
            var renamed = $"@s{slotIndex}_{kv.Key.TrimStart('@')}";
            rewritten = rewritten.Replace(kv.Key, renamed, StringComparison.OrdinalIgnoreCase);
            targetParameters.Add((renamed, kv.Value));
        }

        return rewritten;
    }

    public async Task<int> RemoveMissingPlaylistItemsAsync(long playlistId, CancellationToken cancellationToken = default)
    {
        List<(long Id, string TrackPath)> items;
        await using (var readConnection = await _database.OpenConnectionAsync(cancellationToken))
        {
            items = (await readConnection.QueryAsync<(long Id, string TrackPath)>(new CommandDefinition(
                "SELECT Id, TrackPath FROM playlist_items WHERE PlaylistId = @playlistId;",
                new { playlistId },
                cancellationToken: cancellationToken))).ToList();
        }

        if (items.Count == 0)
        {
            return 0;
        }

        var missingIds = new List<long>();
        foreach (var (id, trackPath) in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(trackPath))
            {
                missingIds.Add(id);
                continue;
            }

            var checkPath = PathUtil.TryNormalize(trackPath, out var normalized) ? normalized : trackPath;
            if (!_pathExists(checkPath))
            {
                missingIds.Add(id);
            }
        }

        if (missingIds.Count == 0)
        {
            return 0;
        }

        await using var writeConnection = await _database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await writeConnection.BeginTransactionAsync(cancellationToken);
        var removed = 0;
        foreach (var batch in missingIds.Chunk(500))
        {
            removed += await writeConnection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM playlist_items WHERE Id IN @batch;",
                new { batch },
                transaction,
                cancellationToken: cancellationToken));
        }

        await writeConnection.ExecuteAsync(new CommandDefinition(
            "UPDATE playlists SET UpdatedAtUtc = @now WHERE Id = @playlistId;",
            new { playlistId, now = DateTime.UtcNow },
            transaction,
            cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);

        if (removed > 0)
        {
            _logger.Debug($"Removed {removed} missing item(s) from playlist {playlistId}.");
        }

        return removed;
    }

    private static async Task<Playlist> EnsureDefaultPlaylistAsync(System.Data.Common.DbConnection connection,
        CancellationToken cancellationToken)
    {
        var existing = await Dapper.SqlMapper.QuerySingleOrDefaultAsync<Playlist>(connection,
            $"SELECT {PlaylistColumns} FROM playlists WHERE IsDefault = 1 LIMIT 1;");
        if (existing is not null)
        {
            return existing;
        }

        var now = DateTime.UtcNow;
        var id = await Dapper.SqlMapper.ExecuteScalarAsync<long>(connection, """
            INSERT INTO playlists (Name, Kind, IsDefault, SortOrder, SmartRulesJson, ViewLayoutJson, CreatedAtUtc, UpdatedAtUtc)
            VALUES ('默认播放列表', 'Normal', 1, 0, NULL, NULL, @now, @now);
            SELECT last_insert_rowid();
            """, new { now });

        return new Playlist
        {
            Id = id,
            Name = "默认播放列表",
            Kind = PlaylistKind.Normal,
            IsDefault = true,
            SortOrder = 0,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
    }
}
