using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Services;

namespace EchoGarage.Infrastructure.Caching;

/// <summary>
/// Stores extracted cover art as plain image files on disk, keyed by album identity or file path.
/// A <c>.none</c> marker records a negative result together with the source file's
/// modification stamp so the file is not parsed again until it actually changes.
/// </summary>
public sealed class FileCoverCache : ICoverCache
{
    private static readonly string[] FolderCoverNames =
        ["cover", "folder", "front", "album", "albumart", "folderart"];

    private static readonly string[] SupportedCoverExtensions =
        [".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif"];

    private const int StripeCount = 32;
    private const int StripeMask = StripeCount - 1;
    private const int MaxAlbumNegativeEntries = 256;
    private static readonly TimeSpan LruTouchInterval = TimeSpan.FromHours(1);

    private readonly IAppLogger _logger;
    private readonly SemaphoreSlim[] _keyGates;
    private readonly SemaphoreSlim _maintenanceGate = new(1, 1);
    private string _coversDirectory;

    /// <summary>裁剪后保留的比例：删到上限的 90%，避免每次启动都为几 MB 反复扫描。</summary>
    private const double TrimTargetRatio = 0.9;

    public FileCoverCache(string coversDirectory, IAppLogger logger)
    {
        _coversDirectory = coversDirectory;
        _logger = logger;
        _keyGates = new SemaphoreSlim[StripeCount];
        for (var i = 0; i < StripeCount; i++)
        {
            _keyGates[i] = new SemaphoreSlim(1, 1);
        }

        Directory.CreateDirectory(_coversDirectory);
    }

    public string CoversDirectory => Volatile.Read(ref _coversDirectory);

    /// <summary>封面缓存目录的容量上限（MB）；0 表示不限制。与波形缓存同一套 LRU 规则。</summary>
    public int LimitMb { get; set; } = 2048;

    public string? Resolve(string? coverKey)
    {
        if (string.IsNullOrWhiteSpace(coverKey))
        {
            return null;
        }

        return ResolveInDirectory(Volatile.Read(ref _coversDirectory), coverKey);
    }

    private static string? ResolveInDirectory(string coversDirectory, string coverKey) =>
        ResolveInDirectory(coversDirectory, coverKey, out _);

    private static string? ResolveInDirectory(string coversDirectory, string coverKey, out DateTime lastWriteTimeUtc)
    {
        lastWriteTimeUtc = default;
        foreach (var extension in SupportedCoverExtensions)
        {
            var candidate = System.IO.Path.Combine(coversDirectory, coverKey + extension);
            // A zero-length file is a leftover from an interrupted write; treat it as missing
            // so the artwork is extracted again instead of being decoded (and failing forever).
            try
            {
                var info = new FileInfo(candidate);
                if (info.Exists && info.Length > 0)
                {
                    lastWriteTimeUtc = info.LastWriteTimeUtc;
                    return candidate;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ignore files disappearing concurrently during invalidation or relocation.
            }
        }

        return null;
    }

    public async Task<string?> EnsureAsync(CoverRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.CoverKey))
        {
            return null;
        }

        var isAlbumKey = request.CoverKey.StartsWith("album_", StringComparison.Ordinal);
        var fastDirectory = Volatile.Read(ref _coversDirectory);
        var existing = ResolveInDirectory(fastDirectory, request.CoverKey, out var existingWriteUtc);

        // 专辑封面热命中快速路径：无需 stat 源目录时间戳、也无需读 .stamp，单次 stat 即返回。
        if (isAlbumKey && existing is not null)
        {
            TouchIfStale(existing, existingWriteUtc);
            return existing;
        }

        var stamp = $"{request.ModifiedAtUtc.Ticks}:{request.FileSize}";
        var fastStampPath = System.IO.Path.Combine(fastDirectory, request.CoverKey + ".stamp");
        if (existing is not null)
        {
            var cachedStamp = await ReadTextIfExistsAsync(fastStampPath, cancellationToken).ConfigureAwait(false);
            if (cachedStamp == stamp)
            {
                TouchIfStale(existing, existingWriteUtc);
                return existing;
            }
        }

        var dirStamp = GetDirectoryStamp(request.TrackPath);
        var negativeEntry = $"{stamp}|dir:{dirStamp}";
        var fastMarker = System.IO.Path.Combine(fastDirectory, request.CoverKey + ".none");

        if (existing is null)
        {
            var fastMarkerContent = await ReadTextIfExistsAsync(fastMarker, cancellationToken).ConfigureAwait(false);
            if (NegativeMarkerMatches(fastMarkerContent, negativeEntry, isAlbumKey))
            {
                return null;
            }
        }

        var gate = GetKeyGate(request.CoverKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var coversDirectory = Volatile.Read(ref _coversDirectory);
            var stampPath = System.IO.Path.Combine(coversDirectory, request.CoverKey + ".stamp");
            var marker = System.IO.Path.Combine(coversDirectory, request.CoverKey + ".none");

            existing = ResolveInDirectory(coversDirectory, request.CoverKey, out existingWriteUtc);
            if (isAlbumKey && existing is not null)
            {
                TouchIfStale(existing, existingWriteUtc);
                return existing;
            }

            if (existing is not null)
            {
                var cachedStamp = await ReadTextIfExistsAsync(stampPath, cancellationToken).ConfigureAwait(false);
                if (cachedStamp == stamp)
                {
                    TouchIfStale(existing, existingWriteUtc);
                    return existing;
                }

                // A per-file cover is stale: the source file changed since it was extracted.
                DeleteCachedEntry(coversDirectory, request.CoverKey);
            }

            var markerContent = await ReadTextIfExistsAsync(marker, cancellationToken).ConfigureAwait(false);
            if (NegativeMarkerMatches(markerContent, negativeEntry, isAlbumKey))
            {
                return null;
            }

            var (bytes, mime) = ExtractFromFile(request.TrackPath);
            string? path = null;
            if (bytes is { Length: > 0 } && ExtensionFor(mime, bytes) is not null)
            {
                path = await WriteAsync(coversDirectory, request.CoverKey, bytes, mime, cancellationToken).ConfigureAwait(false);
            }

            // 内嵌封面缺失或格式不受支持（如损坏/TIFF/PDF 占位图片）时，仍回退查找目录封面，避免误写 .none。
            if (path is null)
            {
                var folderCover = FindFolderCover(request.TrackPath);
                if (folderCover is not null)
                {
                    var folderBytes = await File.ReadAllBytesAsync(folderCover, cancellationToken).ConfigureAwait(false);
                    var folderMime = MimeFromExtension(folderCover);
                    if (folderBytes.Length > 0)
                    {
                        path = await WriteAsync(coversDirectory, request.CoverKey, folderBytes, folderMime, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            if (path is null)
            {
                var updatedMarker = isAlbumKey
                    ? BuildUpdatedAlbumNegativeMarker(markerContent, negativeEntry)
                    : negativeEntry;
                await WriteTextAtomicallyAsync(marker, updatedMarker, cancellationToken).ConfigureAwait(false);
                return null;
            }

            TryDelete(marker);
            await WriteTextAtomicallyAsync(stampPath, stamp, cancellationToken).ConfigureAwait(false);
            return path;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Do not swallow the failure: the image service must not remember this as
            // "no artwork", otherwise one transient I/O problem would blank the cover for the
            // rest of the session.
            _logger.Warn($"Cover extraction failed for {request.TrackPath}: {ex.Message}");
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    private SemaphoreSlim GetKeyGate(string coverKey) =>
        _keyGates[StringComparer.OrdinalIgnoreCase.GetHashCode(coverKey) & StripeMask];

    private async Task AcquireMaintenanceLocksAsync(CancellationToken cancellationToken)
    {
        await _maintenanceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var acquired = 0;
        try
        {
            for (; acquired < _keyGates.Length; acquired++)
            {
                await _keyGates[acquired].WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            for (var i = acquired - 1; i >= 0; i--)
            {
                _keyGates[i].Release();
            }

            _maintenanceGate.Release();
            throw;
        }
    }

    private void ReleaseMaintenanceLocks()
    {
        for (var i = _keyGates.Length - 1; i >= 0; i--)
        {
            _keyGates[i].Release();
        }

        _maintenanceGate.Release();
    }

    private void TouchIfStale(string path, DateTime knownLastWriteTimeUtc)
    {
        try
        {
            var now = DateTime.UtcNow;
            var writeUtc = knownLastWriteTimeUtc != default ? knownLastWriteTimeUtc : File.GetLastWriteTimeUtc(path);
            if (writeUtc < now - LruTouchInterval)
            {
                File.SetLastWriteTimeUtc(path, now);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Debug($"刷新封面缓存时间戳失败 path={path} error={ex.Message}");
        }
    }

    public void Invalidate(string? coverKey)
    {
        if (string.IsNullOrWhiteSpace(coverKey))
        {
            return;
        }

        var gate = GetKeyGate(coverKey);
        gate.Wait();
        try
        {
            DeleteCachedEntry(Volatile.Read(ref _coversDirectory), coverKey);
        }
        finally
        {
            gate.Release();
        }
    }

    private void DeleteCachedEntry(string coversDirectory, string coverKey)
    {
        foreach (var extension in SupportedCoverExtensions)
        {
            TryDelete(System.IO.Path.Combine(coversDirectory, coverKey + extension));
        }

        TryDelete(System.IO.Path.Combine(coversDirectory, coverKey + ".none"));
        TryDelete(System.IO.Path.Combine(coversDirectory, coverKey + ".stamp"));
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            _logger.Debug($"Could not delete cached file {path}: {ex.Message}");
        }
    }

    private static async Task<string?> ReadTextIfExistsAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task WriteTextAtomicallyAsync(string targetPath, string content, CancellationToken cancellationToken)
    {
        var directory = System.IO.Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = targetPath + ".tmp" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(tempPath, content, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                TryDelete(tempPath);
            }
        }
    }

    private static long GetDirectoryStamp(string trackPath)
    {
        try
        {
            var container = MediaPath.GetContainerPath(trackPath);
            var directory = System.IO.Path.GetDirectoryName(container);
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return 0;
            }

            return Directory.GetLastWriteTimeUtc(directory).Ticks;
        }
        catch
        {
            return 0;
        }
    }

    private static bool NegativeMarkerMatches(string? markerContent, string negativeEntry, bool isAlbumKey)
    {
        if (string.IsNullOrWhiteSpace(markerContent))
        {
            return false;
        }

        if (!isAlbumKey)
        {
            return string.Equals(markerContent.Trim(), negativeEntry, StringComparison.Ordinal);
        }

        foreach (var rawLine in markerContent.Split('\n'))
        {
            if (string.Equals(rawLine.Trim(), negativeEntry, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildUpdatedAlbumNegativeMarker(string? existingContent, string negativeEntry)
    {
        var lines = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(existingContent))
        {
            foreach (var rawLine in existingContent.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length > 0 && seen.Add(line))
                {
                    lines.Add(line);
                }
            }
        }

        if (seen.Add(negativeEntry))
        {
            lines.Add(negativeEntry);
        }

        if (lines.Count > MaxAlbumNegativeEntries)
        {
            lines.RemoveRange(0, lines.Count - MaxAlbumNegativeEntries);
        }

        return string.Join('\n', lines);
    }

    /// <summary>
    /// 按 <see cref="LimitMb"/> 裁剪封面缓存：按最后写入时间从旧到新删除，删到上限的 90%。
    /// 同时删除对应的 <c>.stamp</c> / <c>.none</c> 伴生文件，避免留下指向已删封面的标记。
    /// </summary>
    public async Task<int> TrimAsync(CancellationToken cancellationToken = default)
    {
        await AcquireMaintenanceLocksAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var removed = await Task.Run(() => TrimToLimit(cancellationToken), cancellationToken).ConfigureAwait(false);
            if (removed > 0)
            {
                _logger.Info($"封面缓存已按上限裁剪 files={removed} limitMb={LimitMb}");
            }

            return removed;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.Warn($"封面缓存裁剪失败 directory={Volatile.Read(ref _coversDirectory)} error={exception.Message}");
            return 0;
        }
        finally
        {
            ReleaseMaintenanceLocks();
        }
    }

    private int TrimToLimit(CancellationToken cancellationToken)
    {
        var coversDirectory = Volatile.Read(ref _coversDirectory);
        if (LimitMb <= 0 || !Directory.Exists(coversDirectory))
        {
            return 0;
        }

        var limitBytes = (long)LimitMb * 1024 * 1024;
        var files = new List<FileInfo>();
        var liveCoverKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stampPaths = new List<string>();
        var staleTempCutoff = DateTime.UtcNow.AddHours(-1);
        long total = 0;
        foreach (var path in Directory.EnumerateFiles(coversDirectory))
        {
            var fileName = System.IO.Path.GetFileName(path);
            if (fileName.Contains(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(path) < staleTempCutoff)
                    {
                        TryDelete(path);
                    }
                }
                catch
                {
                    // Ignore transient cleanup failure.
                }

                continue;
            }

            var extension = System.IO.Path.GetExtension(path);
            if (string.Equals(extension, ".stamp", StringComparison.OrdinalIgnoreCase))
            {
                stampPaths.Add(path);
                continue;
            }

            if (!SupportedCoverExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(path);
                files.Add(info);
                liveCoverKeys.Add(System.IO.Path.GetFileNameWithoutExtension(path));
                total += info.Length;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.Debug($"封面缓存统计失败 path={path} error={exception.Message}");
            }
        }

        // 顺手清理孤立 .stamp 文件（对应封面图已被删除或手动移除）。
        foreach (var stampPath in stampPaths)
        {
            var key = System.IO.Path.GetFileNameWithoutExtension(stampPath);
            if (!liveCoverKeys.Contains(key))
            {
                TryDelete(stampPath);
            }
        }

        if (total <= limitBytes)
        {
            return 0;
        }

        var target = (long)(limitBytes * TrimTargetRatio);
        var removed = 0;
        foreach (var file in files.OrderBy(info => info.LastWriteTimeUtc))
        {
            if (total <= target)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var key = System.IO.Path.GetFileNameWithoutExtension(file.FullName);
                var length = file.Length;
                file.Delete();
                total -= length;
                removed++;

                // 伴生标记必须一起删：否则 .stamp 会指向一个不存在的封面，.none 会挡住重新提取。
                TryDelete(System.IO.Path.Combine(coversDirectory, key + ".stamp"));
                TryDelete(System.IO.Path.Combine(coversDirectory, key + ".none"));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.Debug($"封面缓存 LRU 删除失败 path={file.FullName} error={exception.Message}");
            }
        }

        return removed;
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await AcquireMaintenanceLocksAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var coversDirectory = Volatile.Read(ref _coversDirectory);
            await Task.Run(() =>
            {
                if (!Directory.Exists(coversDirectory))
                {
                    return;
                }

                foreach (var file in Directory.EnumerateFiles(coversDirectory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        File.Delete(file);
                    }
                    catch (Exception ex)
                    {
                        _logger.Warn($"Could not delete cached cover {file}: {ex.Message}");
                    }
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseMaintenanceLocks();
        }
    }

    public async Task RelocateAsync(string newRoot, CancellationToken cancellationToken = default)
    {
        await AcquireMaintenanceLocksAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(newRoot);
            var oldRoot = Volatile.Read(ref _coversDirectory);

            if (string.Equals(System.IO.Path.GetFullPath(oldRoot), System.IO.Path.GetFullPath(newRoot), StringComparison.OrdinalIgnoreCase))
            {
                Volatile.Write(ref _coversDirectory, newRoot);
                return;
            }

            if (Directory.Exists(oldRoot))
            {
                await Task.Run(() =>
                {
                    foreach (var file in Directory.EnumerateFiles(oldRoot))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            File.Move(file, System.IO.Path.Combine(newRoot, System.IO.Path.GetFileName(file)), overwrite: true);
                        }
                        catch (Exception ex)
                        {
                            _logger.Warn($"Could not move cached cover {file}: {ex.Message}");
                        }
                    }
                }, cancellationToken).ConfigureAwait(false);
            }

            Volatile.Write(ref _coversDirectory, newRoot);
        }
        finally
        {
            ReleaseMaintenanceLocks();
        }
    }

    private (byte[]? Bytes, string? Mime) ExtractFromFile(string trackPath)
    {
        try
        {
            using var file = TagLib.File.Create(trackPath, TagLib.ReadStyle.None);
            var pictures = file.Tag.Pictures;
            if (pictures is { Length: > 0 })
            {
                var picture = pictures.FirstOrDefault(p => p.Type == TagLib.PictureType.FrontCover && p.Data.Count > 0)
                              ?? pictures.FirstOrDefault(p => p.Data.Count > 0);
                if (picture is not null)
                {
                    return (picture.Data.Data, picture.MimeType ?? GuessMime(picture.Data.Data));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Debug($"TagLib cover read failed for {trackPath}: {ex.Message}");
        }

        return (null, null);
    }

    private static string? FindFolderCover(string trackPath)
    {
        try
        {
            var directory = System.IO.Path.GetDirectoryName(trackPath);
            if (directory is null || !Directory.Exists(directory))
            {
                return null;
            }

            var candidates = Directory.EnumerateFiles(directory)
                .Where(f => SupportedCoverExtensions.Contains(System.IO.Path.GetExtension(f).ToLowerInvariant()))
                .ToList();

            foreach (var name in FolderCoverNames)
            {
                var match = candidates.FirstOrDefault(f =>
                    string.Equals(System.IO.Path.GetFileNameWithoutExtension(f), name, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    return match;
                }
            }

            return candidates.Count == 1 ? candidates[0] : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> WriteAsync(
        string coversDirectory,
        string coverKey,
        byte[] bytes,
        string? mime,
        CancellationToken cancellationToken)
    {
        var extension = ExtensionFor(mime, bytes);
        if (extension is null)
        {
            return null;
        }

        var path = System.IO.Path.Combine(coversDirectory, coverKey + extension);
        Directory.CreateDirectory(coversDirectory);

        // Write to a temporary file and move it into place atomically: a concurrent reader
        // must never observe a half-written image file (decoding one would fail permanently
        // in the old implementation that remembered the miss).
        var tempPath = path + ".tmp" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(tempPath, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                TryDelete(tempPath);
            }
        }

        // Remove any stale sibling cover files with other extensions (e.g. old .jpg when new cover is .png)
        // so Resolve() cannot keep picking the stale extension.
        foreach (var otherExtension in SupportedCoverExtensions)
        {
            if (!string.Equals(otherExtension, extension, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(System.IO.Path.Combine(coversDirectory, coverKey + otherExtension));
            }
        }

        return path;
    }

    private static string? ExtensionFor(string? mime, byte[] bytes)
    {
        // 优先依据真实文件头魔数判断格式，避免错误声明的 MIME（例如 PNG 标成 image/jpeg，或纯 RIFF 非 WEBP 数据）污染缓存扩展名。
        if (bytes.Length >= 4 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            return ".png";
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return ".jpg";
        }

        if (bytes.Length >= 12 &&
            bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F' &&
            bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P')
        {
            return ".webp";
        }

        if (bytes.Length >= 6 &&
            bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == '8' &&
            (bytes[4] == '7' || bytes[4] == '9') && bytes[5] == 'a')
        {
            return ".gif";
        }

        if (bytes.Length >= 2 && bytes[0] == 'B' && bytes[1] == 'M')
        {
            return ".bmp";
        }

        return mime?.Trim().ToLowerInvariant() switch
        {
            "image/jpeg" or "image/jpg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            "image/bmp" => ".bmp",
            "image/gif" => ".gif",
            _ => null
        };
    }

    private static string? MimeFromExtension(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".gif" => "image/gif",
        _ => null
    };

    private static string? GuessMime(byte[] bytes)
    {
        if (bytes.Length > 3 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            return "image/png";
        }

        return "image/jpeg";
    }
}
