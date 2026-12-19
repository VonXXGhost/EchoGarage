using System.Globalization;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using Microsoft.Data.Sqlite;

namespace EchoGarage.Infrastructure.Data;

/// <summary>
/// 高频读路径的强类型 <see cref="SqliteDataReader"/> 物化器：避免 Dapper 反射/装箱开销，
/// 并在单次查询内对高频重复字符串（专辑、艺术家、流派、格式、封面键）做轻量字符串池去重，
/// 显著降低万级曲目加载时的托管堆分配与 GC 压力。
/// </summary>
internal static class SqliteTrackReader
{
    public static async Task<List<Track>> ReadLibraryTracksAsync(
        SqliteCommand command,
        CancellationToken cancellationToken,
        int initialCapacity = 256)
    {
        var list = new List<Track>(initialCapacity);
        var stringPool = new HashSet<string>(512, StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new Track
            {
                Id = reader.GetInt64(0),
                Path = reader.GetString(1),
                FolderId = reader.IsDBNull(2) ? null : reader.GetInt64(2),
                IsInLibrary = reader.GetInt64(3) != 0,
                IsMissing = reader.GetInt64(4) != 0,
                Title = reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
                Artist = ReadPooledString(reader, 6, stringPool),
                Album = ReadPooledString(reader, 7, stringPool),
                AlbumArtist = ReadPooledString(reader, 8, stringPool),
                Composer = ReadPooledString(reader, 9, stringPool),
                Genre = ReadPooledString(reader, 10, stringPool),
                Comment = reader.IsDBNull(11) ? string.Empty : reader.GetString(11),
                Year = reader.IsDBNull(12) ? null : reader.GetInt32(12),
                TrackNumber = reader.GetInt32(13),
                DiscNumber = reader.GetInt32(14),
                Rating = reader.GetInt32(15),
                DurationMs = reader.GetInt64(16),
                Bitrate = reader.GetInt32(17),
                SampleRate = reader.GetInt32(18),
                Channels = reader.GetInt32(19),
                Codec = ReadPooledString(reader, 20, stringPool),
                FileSize = reader.GetInt64(21),
                ModifiedAtUtc = ReadDateTimeUtc(reader, 22),
                AddedAtUtc = ReadDateTimeUtc(reader, 23),
                LastPlayedAtUtc = reader.IsDBNull(24) ? null : ReadDateTimeUtc(reader, 24),
                PlayCount = reader.GetInt32(25),
                CoverKey = ReadNullablePooledString(reader, 26, stringPool)
            });
        }

        return list;
    }

    public static async Task<List<Track>> ReadSnapshotTracksAsync(
        SqliteCommand command,
        CancellationToken cancellationToken,
        int initialCapacity = 128)
    {
        var list = new List<Track>(initialCapacity);
        var stringPool = new HashSet<string>(256, StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new Track
            {
                Id = reader.GetInt64(0),
                FolderId = reader.IsDBNull(1) ? null : reader.GetInt64(1),
                PlaylistItemId = reader.GetInt64(2),
                Path = reader.GetString(3),
                IsInLibrary = reader.GetInt64(4) != 0,
                IsMissing = reader.GetInt64(5) != 0,
                Title = reader.IsDBNull(6) ? string.Empty : reader.GetString(6),
                Artist = ReadPooledString(reader, 7, stringPool),
                Album = ReadPooledString(reader, 8, stringPool),
                AlbumArtist = ReadPooledString(reader, 9, stringPool),
                Composer = ReadPooledString(reader, 10, stringPool),
                Genre = ReadPooledString(reader, 11, stringPool),
                Comment = reader.IsDBNull(12) ? string.Empty : reader.GetString(12),
                Year = reader.IsDBNull(13) ? null : reader.GetInt32(13),
                TrackNumber = reader.GetInt32(14),
                DiscNumber = reader.GetInt32(15),
                Rating = reader.GetInt32(16),
                DurationMs = reader.GetInt64(17),
                Bitrate = reader.GetInt32(18),
                SampleRate = reader.GetInt32(19),
                Channels = reader.GetInt32(20),
                Codec = ReadPooledString(reader, 21, stringPool),
                FileSize = reader.GetInt64(22),
                ModifiedAtUtc = ReadDateTimeUtc(reader, 23),
                AddedAtUtc = ReadDateTimeUtc(reader, 24),
                LastPlayedAtUtc = reader.IsDBNull(25) ? null : ReadDateTimeUtc(reader, 25),
                PlayCount = reader.GetInt32(26),
                CoverKey = ReadNullablePooledString(reader, 27, stringPool)
            });
        }

        return list;
    }

    public static async Task<List<TrackState>> ReadTrackStatesAsync(
        SqliteCommand command,
        CancellationToken cancellationToken,
        int initialCapacity = 512)
    {
        var list = new List<TrackState>(initialCapacity);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new TrackState
            {
                Path = reader.GetString(0),
                ModifiedAtUtc = ReadDateTimeUtc(reader, 1),
                FileSize = reader.GetInt64(2),
                IsMissing = reader.GetInt64(3) != 0,
                DurationMs = reader.GetInt64(4)
            });
        }

        return list;
    }

    public static string FormatUtcDateTime(DateTime value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public static DateTime ParseUtcDateTime(string text)
    {
        if (DateTime.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var exact))
        {
            return exact;
        }

        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed;
        }

        return DateTime.MinValue;
    }

    private static DateTime ReadDateTimeUtc(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? DateTime.MinValue : ParseUtcDateTime(reader.GetString(ordinal));

    private static string ReadPooledString(SqliteDataReader reader, int ordinal, HashSet<string> pool)
    {
        if (reader.IsDBNull(ordinal))
        {
            return string.Empty;
        }

        var value = reader.GetString(ordinal);
        if (value.Length == 0)
        {
            return string.Empty;
        }

        if (pool.TryGetValue(value, out var existing))
        {
            return existing;
        }

        pool.Add(value);
        return value;
    }

    private static string? ReadNullablePooledString(SqliteDataReader reader, int ordinal, HashSet<string> pool)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        var value = reader.GetString(ordinal);
        if (value.Length == 0)
        {
            return string.Empty;
        }

        if (pool.TryGetValue(value, out var existing))
        {
            return existing;
        }

        pool.Add(value);
        return value;
    }
}
