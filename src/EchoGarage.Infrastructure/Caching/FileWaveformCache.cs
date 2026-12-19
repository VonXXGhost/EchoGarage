using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Audio;

namespace EchoGarage.Infrastructure.Caching;

/// <summary>波形缓存用来校验源文件是否变动的轻量戳记。</summary>
public readonly record struct WaveformSourceStamp(long Length, long ModifiedTicks);

/// <summary>
/// ADR-015 §7 的波形缓存：每首曲目一个 <c>wave_&lt;sha1(路径)&gt;.wfm</c>，EGWV v1 二进制格式，
/// 载入时用源文件的 size + mtime 校验新鲜度，写入后按容量上限做 LRU 清理。
/// 与 <see cref="FileCoverCache"/> 保持同样的目录 / 原子写 / Relocate 语义。
/// </summary>
public sealed class FileWaveformCache : IWaveformCache
{
    /// <summary>EGWV 格式版本（ADR-015 §7.2 偏移 4）。</summary>
    public const int FormatVersion = 1;

    /// <summary>固定头长度（ADR-015 §7.2）。</summary>
    public const int HeaderSize = 72;

    /// <summary>每列字节数：height / low / mid / high（ADR-015 §7.2）。</summary>
    public const int BytesPerColumn = 4;

    private static readonly byte[] MagicBytes = "EGWV"u8.ToArray();
    private const string FilePrefix = "wave_";
    private const string FileExtension = ".wfm";
    private const double TrimTargetRatio = 0.9;
    private const int TrimWriteInterval = 16;
    private static readonly TimeSpan LruTouchInterval = TimeSpan.FromHours(1);

    private readonly IAppLogger _logger;
    private readonly int _analyzerVersion;
    private readonly Func<string, WaveformSourceStamp?>? _sourceStampResolver;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private string _directory;
    private int _writesSinceTrim;
    private long _bytesSinceTrim;

    /// <param name="directory">Waveforms 目录（本类会把它当作最终目录，不再拼子目录）。</param>
    /// <param name="logger">日志。</param>
    /// <param name="analyzerVersion">分析器版本；写入头部，版本不同视为失效。</param>
    /// <param name="sourceStampResolver">
    /// 把播放路径映射到用于缓存校验的源戳记；CUE 分轨把音频文件、.cue 文件与分轨起止区间
    /// 一并纳入校验，避免离线修改 .cue 后继续命中旧区间波形。null 表示按路径直接读磁盘 FileInfo。
    /// </param>
    public FileWaveformCache(
        string directory,
        IAppLogger logger,
        int analyzerVersion = WaveformAnalyzer.AnalyzerVersion,
        Func<string, WaveformSourceStamp?>? sourceStampResolver = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _sourceStampResolver = sourceStampResolver;
        _analyzerVersion = analyzerVersion;
        _directory = directory;
        System.IO.Directory.CreateDirectory(_directory);
    }

    /// <summary>缓存目录（Waveforms）。</summary>
    public string Directory => Volatile.Read(ref _directory);

    /// <summary>缓存容量上限（MB），0 表示不限。默认 256 MB（ADR-015 §7.5）。</summary>
    public int LimitMb { get; set; } = 256;

    public async Task<WaveformPeaks?> TryLoadAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        var cachePath = GetCachePath(filePath);
        if (!File.Exists(cachePath))
        {
            return null;
        }

        var data = await TryReadCacheBytesAsync(cachePath, cancellationToken).ConfigureAwait(false);
        if (data is null)
        {
            return null;
        }

        var stamp = ResolveSourceStamp(filePath);
        if (stamp is not { } source)
        {
            // 源文件不在了，缓存没有继续存在的意义。
            TryDelete(cachePath, "源文件不存在");
            return null;
        }

        var peaks = Parse(data, source);
        if (peaks is null)
        {
            // 损坏 / 版本不符 / 时间戳过期：删掉重算（ADR-015 §7.2）。
            TryDelete(cachePath, "缓存校验失败");
            return null;
        }

        // 命中按 1 小时节流刷新 LRU 时间戳（与封面缓存一致），避免同一首歌反复重播造成高频 NTFS 元数据写入。
        try
        {
            var now = DateTime.UtcNow;
            if (File.GetLastWriteTimeUtc(cachePath) < now - LruTouchInterval)
            {
                File.SetLastWriteTimeUtc(cachePath, now);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.Debug($"刷新波形缓存时间戳失败 path={cachePath} error={exception.Message}");
        }

        return peaks;
    }

    private async Task<byte[]?> TryReadCacheBytesAsync(string cachePath, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await using var stream = new FileStream(
                    cachePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096,
                    useAsync: true);
                using var memory = new MemoryStream(stream.CanSeek ? (int)Math.Min(stream.Length, int.MaxValue) : 0);
                await stream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
                return memory.ToArray();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == 0)
                {
                    await Task.Delay(15, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                _logger.Warn($"读取波形缓存失败 path={cachePath} error={exception.Message}");
                return null;
            }
        }

        return null;
    }

    public async Task SaveAsync(string filePath, WaveformPeaks peaks, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("音频路径不能为空。", nameof(filePath));
        }

        ArgumentNullException.ThrowIfNull(peaks);

        if (!peaks.IsComplete)
        {
            // 服务层只应提交完成快照；这里再兜一层，避免把半成品写进缓存。
            _logger.Debug($"跳过未完成的波形快照 path={filePath} valid={peaks.ValidCount} total={peaks.ColumnCount}");
            return;
        }

        var columnCount = peaks.ColumnCount;
        if (peaks.Height.Length < columnCount || peaks.Low.Length < columnCount ||
            peaks.Mid.Length < columnCount || peaks.High.Length < columnCount)
        {
            throw new ArgumentException("WaveformPeaks 的列数组长度小于 ColumnCount。", nameof(peaks));
        }

        var stamp = ResolveSourceStamp(filePath);
        if (stamp is not { } source)
        {
            _logger.Warn($"源文件不存在，跳过写入波形缓存 path={filePath}");
            return;
        }

        var data = BuildFile(peaks, source);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = Volatile.Read(ref _directory);
            System.IO.Directory.CreateDirectory(directory);
            var cachePath = GetCachePath(filePath, directory);

            var tempPath = $"{cachePath}.{Guid.NewGuid().ToString("N")[..8]}.tmp";
            try
            {
                await File.WriteAllBytesAsync(tempPath, data, cancellationToken).ConfigureAwait(false);
                File.Move(tempPath, cachePath, overwrite: true);
            }
            finally
            {
                TryDelete(tempPath, "写入临时文件清理");
            }

            _writesSinceTrim++;
            _bytesSinceTrim += data.Length;
            if (LimitMb > 0 &&
                (_writesSinceTrim >= TrimWriteInterval || _bytesSinceTrim >= (long)LimitMb * 1024 * 1024 / 10))
            {
                if (TryTrimToLimit(cachePath, out _))
                {
                    _writesSinceTrim = 0;
                    _bytesSinceTrim = 0;
                }
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public void Invalidate(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        _writeGate.Wait();
        try
        {
            TryDelete(GetCachePath(filePath), "主动失效");
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = Volatile.Read(ref _directory);
            _writesSinceTrim = 0;
            _bytesSinceTrim = 0;
            await Task.Run(
                () =>
                {
                    try
                    {
                        if (!System.IO.Directory.Exists(directory))
                        {
                            return;
                        }

                        var removed = 0;
                        foreach (var file in EnumerateCacheFiles(directory))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            try
                            {
                                file.Delete();
                                removed++;
                            }
                            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                            {
                                _logger.Warn($"删除波形缓存失败 path={file.FullName} error={exception.Message}");
                            }
                        }

                        _logger.Info($"已清空波形缓存 directory={directory} files={removed}");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        _logger.Warn($"清空波形缓存失败 directory={directory} error={exception.Message}");
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task RelocateAsync(string newRoot, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(newRoot))
        {
            return;
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var oldDirectory = Volatile.Read(ref _directory);
            if (string.Equals(Path.GetFullPath(newRoot), Path.GetFullPath(oldDirectory), StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await Task.Run(
                () =>
                {
                    System.IO.Directory.CreateDirectory(newRoot);
                    if (System.IO.Directory.Exists(oldDirectory))
                    {
                        foreach (var source in EnumerateCacheFiles(oldDirectory))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var target = Path.Combine(newRoot, source.Name);
                            try
                            {
                                File.Move(source.FullName, target, overwrite: true);
                            }
                            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                            {
                                _logger.Warn($"迁移波形缓存失败 from={source.FullName} to={target} error={exception.Message}");
                            }
                        }
                    }

                    Volatile.Write(ref _directory, newRoot);
                    _logger.Info($"波形缓存目录已迁移 from={oldDirectory} to={newRoot}");
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.Warn($"迁移波形缓存目录失败 from={Volatile.Read(ref _directory)} to={newRoot} error={exception.Message}");
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>按当前上限立即裁剪（不跳过任何文件），返回删除数量。</summary>
    public async Task<int> TrimAsync(CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (succeeded, removed) = await Task.Run(
                () =>
                {
                    var ok = TryTrimToLimit(null, out var count);
                    return (ok, count);
                },
                cancellationToken).ConfigureAwait(false);
            if (succeeded)
            {
                _writesSinceTrim = 0;
                _bytesSinceTrim = 0;
            }

            if (removed > 0)
            {
                _logger.Info($"波形缓存已按上限裁剪 files={removed} limitMb={LimitMb}");
            }

            return removed;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.Warn($"波形缓存裁剪失败 directory={Volatile.Read(ref _directory)} error={exception.Message}");
            return 0;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private WaveformSourceStamp? ResolveSourceStamp(string filePath)
    {
        if (_sourceStampResolver is not null)
        {
            try
            {
                return _sourceStampResolver(filePath);
            }
            catch (Exception ex)
            {
                _logger.Debug($"波形缓存源戳解析失败 path={filePath} error={ex.Message}");
                return null;
            }
        }

        try
        {
            var info = new FileInfo(filePath);
            return info.Exists ? new WaveformSourceStamp(info.Length, info.LastWriteTimeUtc.Ticks) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _logger.Debug($"波形缓存源文件读取失败 path={filePath} error={ex.Message}");
            return null;
        }
    }

    /// <summary>源文件路径 → 缓存文件路径（SHA-1 前 20 位十六进制，ADR-015 §7.1）。</summary>
    private string GetCachePath(string filePath, string? directory = null)
    {
        var canonical = PathUtil.TryNormalize(filePath, out var normalizedPath)
            ? normalizedPath
            : filePath.Trim();
        var normalized = canonical.ToUpperInvariant();
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(normalized)))[..20].ToLowerInvariant();
        return Path.Combine(directory ?? Volatile.Read(ref _directory), FilePrefix + hash + FileExtension);
    }

    private IEnumerable<FileInfo> EnumerateCacheFiles(string directory)
    {
        var info = new DirectoryInfo(directory);
        return info.Exists
            ? info.GetFiles("*" + FileExtension, SearchOption.TopDirectoryOnly)
            : [];
    }

    /// <summary>把快照编码成 EGWV v1 字节（72 字节头 + 每列 4 字节，ADR-015 §7.2）。</summary>
    private byte[] BuildFile(WaveformPeaks peaks, WaveformSourceStamp source)
    {
        var columnCount = peaks.ColumnCount;
        var data = new byte[HeaderSize + columnCount * BytesPerColumn];
        var span = data.AsSpan();

        MagicBytes.CopyTo(span);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..], (ushort)FormatVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..], HeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(span[8..], _analyzerVersion);
        BinaryPrimitives.WriteInt32LittleEndian(span[12..], peaks.SampleRate);
        BinaryPrimitives.WriteUInt16LittleEndian(span[16..], (ushort)Math.Clamp(peaks.ColumnsPerSecond, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(span[18..], (ushort)Math.Clamp(WaveformMath.LowCrossoverHz, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..], (ushort)Math.Clamp(WaveformMath.HighCrossoverHz, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..], 0);
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], columnCount);
        BinaryPrimitives.WriteInt64LittleEndian(span[28..], peaks.Duration.Ticks);
        BinaryPrimitives.WriteInt64LittleEndian(span[36..], source.Length);
        BinaryPrimitives.WriteInt64LittleEndian(span[44..], source.ModifiedTicks);
        BinaryPrimitives.WriteSingleLittleEndian(span[52..], (float)peaks.FloorDb);
        BinaryPrimitives.WriteSingleLittleEndian(span[56..], (float)peaks.CeilingDb);
        span.Slice(60, 12).Clear();

        for (var i = 0; i < columnCount; i++)
        {
            var offset = HeaderSize + i * BytesPerColumn;
            data[offset] = peaks.Height[i];
            data[offset + 1] = peaks.Low[i];
            data[offset + 2] = peaks.Mid[i];
            data[offset + 3] = peaks.High[i];
        }

        return data;
    }

    /// <summary>解析并校验缓存字节；任何一项不符都返回 null（调用方负责删除）。</summary>
    private WaveformPeaks? Parse(byte[] data, WaveformSourceStamp source)
    {
        if (data.Length < HeaderSize)
        {
            return null;
        }

        var span = data.AsSpan();
        if (!span[..4].SequenceEqual(MagicBytes) ||
            BinaryPrimitives.ReadUInt16LittleEndian(span[4..]) != FormatVersion ||
            BinaryPrimitives.ReadUInt16LittleEndian(span[6..]) != HeaderSize ||
            BinaryPrimitives.ReadInt32LittleEndian(span[8..]) != _analyzerVersion)
        {
            return null;
        }

        var sampleRate = BinaryPrimitives.ReadInt32LittleEndian(span[12..]);
        var columnsPerSecond = BinaryPrimitives.ReadUInt16LittleEndian(span[16..]);
        var columnCount = BinaryPrimitives.ReadInt32LittleEndian(span[24..]);
        if (sampleRate <= 0 || columnsPerSecond == 0 || columnCount < 0 ||
            data.Length != HeaderSize + (long)columnCount * BytesPerColumn)
        {
            return null;
        }

        var durationTicks = BinaryPrimitives.ReadInt64LittleEndian(span[28..]);
        var sourceLength = BinaryPrimitives.ReadInt64LittleEndian(span[36..]);
        var sourceModifiedTicks = BinaryPrimitives.ReadInt64LittleEndian(span[44..]);
        if (durationTicks < 0 || sourceLength != source.Length ||
            sourceModifiedTicks != source.ModifiedTicks)
        {
            return null;
        }

        var height = new byte[columnCount];
        var low = new byte[columnCount];
        var mid = new byte[columnCount];
        var high = new byte[columnCount];
        for (var i = 0; i < columnCount; i++)
        {
            var offset = HeaderSize + i * BytesPerColumn;
            var lowValue = data[offset + 1];
            var midValue = data[offset + 2];
            var highValue = data[offset + 3];
            if (lowValue + midValue + highValue != 255)
            {
                return null;
            }

            height[i] = data[offset];
            low[i] = lowValue;
            mid[i] = midValue;
            high[i] = highValue;
        }

        return new WaveformPeaks
        {
            ColumnsPerSecond = columnsPerSecond,
            ColumnCount = columnCount,
            ValidCount = columnCount,
            Duration = TimeSpan.FromTicks(durationTicks),
            SampleRate = sampleRate,
            FloorDb = BinaryPrimitives.ReadSingleLittleEndian(span[52..]),
            CeilingDb = BinaryPrimitives.ReadSingleLittleEndian(span[56..]),
            Height = height,
            Low = low,
            Mid = mid,
            High = high,
        };
    }

    /// <summary>
    /// 超过上限时按 LastWriteTimeUtc 从旧到新删到 90%。<paramref name="keepPath"/> 非空时跳过该文件
    /// （刚写入的那首不能被自己挤掉）；返回是否成功完成扫描与实际删除数量。
    /// </summary>
    private bool TryTrimToLimit(string? keepPath, out int removed)
    {
        removed = 0;
        if (LimitMb <= 0)
        {
            return true;
        }

        var directory = Volatile.Read(ref _directory);
        var limitBytes = (long)LimitMb * 1024 * 1024;
        var fullKeepPath = string.IsNullOrWhiteSpace(keepPath) ? null : Path.GetFullPath(keepPath);
        try
        {
            var entries = new List<(FileInfo Info, long Length, DateTime LastWriteUtc)>();
            long total = 0;
            foreach (var file in EnumerateCacheFiles(directory))
            {
                try
                {
                    var length = file.Length;
                    var lastWriteUtc = file.LastWriteTimeUtc;
                    entries.Add((file, length, lastWriteUtc));
                    total += length;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _logger.Debug($"波形缓存统计跳过文件 path={file.FullName} error={exception.Message}");
                }
            }

            if (total <= limitBytes)
            {
                return true;
            }

            var target = (long)(limitBytes * TrimTargetRatio);
            foreach (var (file, length, _) in entries.OrderBy(entry => entry.LastWriteUtc))
            {
                if (total <= target)
                {
                    break;
                }

                if (fullKeepPath is not null &&
                    string.Equals(file.FullName, fullKeepPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    file.Delete();
                    total -= length;
                    removed++;
                }
                catch (FileNotFoundException)
                {
                    total -= length;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _logger.Warn($"波形缓存 LRU 删除失败 path={file.FullName} error={exception.Message}");
                }
            }

            if (removed > 0)
            {
                _logger.Debug($"波形缓存 LRU 清理 files={removed} remainingBytes={total} limitBytes={limitBytes}");
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.Warn($"波形缓存 LRU 清理失败 directory={directory} error={exception.Message}");
            return false;
        }
    }

    private void TryDelete(string path, string reason)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.Debug($"删除波形缓存失败 path={path} reason={reason} error={exception.Message}");
        }
    }
}
