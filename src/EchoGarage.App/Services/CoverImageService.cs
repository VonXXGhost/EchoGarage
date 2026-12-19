using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media.Imaging;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Services;

namespace EchoGarage.App.Services;

/// <summary>
/// Decodes cached cover images for the UI and keeps a bounded in-memory LRU so scrolling
/// does not re-decode the same album art. Decoding stays off the UI thread.
///
/// Two rules keep the list reliable while the user scrolls quickly:
/// <list type="bullet">
/// <item>Concurrent requests for the same cover are coalesced into a single extraction/decode.</item>
/// <item>A transient failure (I/O, lock, decode error) is never cached as "no artwork" — only a
/// confirmed negative result from the cover cache is remembered, so a later request retries.</item>
/// </list>
/// </summary>
public sealed class CoverImageService : IDisposable
{
    /// <summary>内存缓存的硬上限：1 GB（owner 规范，2026-11-21）。</summary>
    public const long MemoryCacheByteLimit = 1024L * 1024 * 1024;

    /// <summary>
    /// 条目数上限。真正限制内存的是 <see cref="MemoryCacheByteLimit"/>；这里只防止
    /// “大量极小条目”把链表撑得过长（每条约 100 字节开销）。
    /// </summary>
    private const int MemoryCacheEntryLimit = 512;

    private readonly ICoverCache _cache;
    private readonly IAppLogger _logger;
    private readonly ConcurrentDictionary<string, BitmapSource?> _images = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, InFlightEntry> _inFlight = new(StringComparer.Ordinal);

    // 每次 Invalidate / Clear 都给受影响的键递增版本号（与 _images / _budget 同受 _lruGate 保护）：
    // 已经开始的加载任务只能把结果交给当时的调用者，不能把旧图（或旧“无封面”结论）写回缓存，
    // 否则手动刷新会被并发中的旧解码覆盖，界面看起来“刷新了但还是旧封面”。
    private readonly Dictionary<string, long> _keyVersions = new(StringComparer.Ordinal);
    private readonly CoverCacheBudget _budget = new(MemoryCacheByteLimit, MemoryCacheEntryLimit);
    private readonly object _lruGate = new();
    private readonly SemaphoreSlim _concurrency = new(3, 3);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _disposeToken;
    private volatile bool _disposed;

    /// <summary>内存缓存的当前条目数与估算占用（诊断 / 设置界面用）。</summary>
    public (int Entries, long Bytes) MemoryCacheStats
    {
        get
        {
            lock (_lruGate)
            {
                return (_budget.Count, _budget.Bytes);
            }
        }
    }

    internal int CachedImageCount
    {
        get
        {
            lock (_lruGate)
            {
                return _images.Count;
            }
        }
    }

    public CoverImageService(ICoverCache cache, IAppLogger logger)
    {
        _cache = cache;
        _logger = logger;
        _disposeToken = _disposeCts.Token;
    }

    public void ClearMemoryCache()
    {
        lock (_lruGate)
        {
            BumpVersionsLocked(_images.Keys);
            BumpVersionsLocked(_inFlight.Keys);
            _images.Clear();
            _inFlight.Clear();
            _budget.Clear();
        }
    }

    public void Invalidate(string? coverKey)
    {
        if (string.IsNullOrWhiteSpace(coverKey))
        {
            return;
        }

        var suffix = "|" + coverKey;
        lock (_lruGate)
        {
            foreach (var key in _images.Keys.Where(k => k.EndsWith(suffix, StringComparison.Ordinal)).ToList())
            {
                _images.TryRemove(key, out _);
                BumpVersionLocked(key);
                // 同步摘除 LRU 节点，否则账本里会堆积已经没有对应图片的僵尸条目。
                _budget.Remove(key);
            }

            // 正在提取 / 解码同一封面的任务也一并摘掉：之后的请求必须重新读文件，
            // 而不是复用 Invalidate 之前就启动的旧任务。
            foreach (var key in _inFlight.Keys.Where(k => k.EndsWith(suffix, StringComparison.Ordinal)).ToList())
            {
                BumpVersionLocked(key);
                _inFlight.TryRemove(key, out _);
            }
        }
    }

    private void BumpVersionLocked(string memoryKey) =>
        _keyVersions[memoryKey] = _keyVersions.TryGetValue(memoryKey, out var current) ? current + 1 : 1;

    private void BumpVersionsLocked(IEnumerable<string> memoryKeys)
    {
        foreach (var key in memoryKeys.ToList())
        {
            BumpVersionLocked(key);
        }
    }

    private long ReadVersionLocked(string memoryKey) =>
        _keyVersions.TryGetValue(memoryKey, out var version) ? version : 0;

    private long ReadVersion(string memoryKey)
    {
        lock (_lruGate)
        {
            return ReadVersionLocked(memoryKey);
        }
    }

    public async Task<BitmapSource?> GetAsync(CoverRequest request, int decodeWidth, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(request.CoverKey))
        {
            return null;
        }

        var memoryKey = $"{decodeWidth}|{request.CoverKey}";
        if (_images.TryGetValue(memoryKey, out var cached))
        {
            Touch(memoryKey);
            return cached;
        }

        // Many list rows can request the same album cover within a few milliseconds while the
        // user scrolls. Coalesce them into one extraction + decode instead of queuing duplicates.
        // 引用计数共享任务：单个调用者取消只减少等待计数（不连累正在等待同一封面的其它调用者）；
        // 当某封面的所有调用者都已滚出视口取消时，立刻取消底层任务释放 _concurrency 槽位。
        InFlightEntry entry;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            entry = _inFlight.GetOrAdd(memoryKey, key =>
            {
                var initialVersion = ReadVersion(key);
                var created = new InFlightEntry(_disposeToken);
                created.Start(() => Task.Run(() => LoadThroughAsync(key, request, decodeWidth, initialVersion, created, created.Token)));
                return created;
            });

            if (entry.TryAcquireCaller())
            {
                break;
            }

            // That entry already lost all callers and canceled; evict and start a fresh one.
            _inFlight.TryRemove(new KeyValuePair<string, InFlightEntry>(memoryKey, entry));
        }

        try
        {
            return await entry.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (entry.ReleaseCaller())
            {
                _inFlight.TryRemove(new KeyValuePair<string, InFlightEntry>(memoryKey, entry));
            }
        }
    }

    private async Task<BitmapSource?> LoadThroughAsync(
        string memoryKey,
        CoverRequest request,
        int decodeWidth,
        long version,
        InFlightEntry selfEntry,
        CancellationToken cancellationToken)
    {
        try
        {
            if (_disposed)
            {
                return null;
            }

            if (_images.TryGetValue(memoryKey, out var cached))
            {
                return cached;
            }

            var acquired = false;
            try
            {
                await _concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired = true;
            }
            catch (ObjectDisposedException)
            {
                return null;
            }

            try
            {
                if (_disposed)
                {
                    return null;
                }

                if (_images.TryGetValue(memoryKey, out cached))
                {
                    return cached;
                }

                string? path;
                try
                {
                    path = await _cache.EnsureAsync(request, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Transient extraction failure: do not remember it, a later request may succeed.
                    _logger.Warn($"Cover extraction failed for {request.TrackPath}: {ex.Message}");
                    return null;
                }

                if (path is null)
                {
                    // The cache confirmed there is no artwork for this track (negative marker).
                    if (!TryRemember(memoryKey, version, null))
                    {
                        _logger.Debug($"Cover load discarded (invalidated): {request.TrackPath}");
                    }

                    return null;
                }

                BitmapSource? bitmap = null;
                try
                {
                    bitmap = await Task.Run(() => LoadBitmap(path, decodeWidth), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.Warn($"Cover decode failed for {path}: {ex.Message}");
                }

                if (bitmap is null)
                {
                    // A cached file may be unreadable (interrupted write, locked file…). Retry later
                    // instead of poisoning the memory cache with a permanent miss.
                    _logger.Debug($"Cover decode returned no image: {path}");
                    return null;
                }

                if (!TryRemember(memoryKey, version, bitmap))
                {
                    // 刷新已经清掉这张封面并重新加载：旧任务的结果只能交给当时的调用者，
                    // 不能覆盖刷新后的新图。
                    _logger.Debug($"Cover load discarded (invalidated): {request.TrackPath}");
                }

                return bitmap;
            }
            finally
            {
                if (acquired)
                {
                    try
                    {
                        _concurrency.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Ignore during shutdown.
                    }
                }
            }
        }
        finally
        {
            _inFlight.TryRemove(KeyValuePair.Create(memoryKey, selfEntry));
            selfEntry.CompleteAndDisposeCts();
        }
    }

    private sealed class InFlightEntry
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cts;
        private int _activeCallers;
        private bool _canceled;
        private bool _completed;
        private Task<BitmapSource?>? _task;

        public InFlightEntry(CancellationToken disposeToken)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(disposeToken);
        }

        public CancellationToken Token => _cts.Token;

        public Task<BitmapSource?> Task => _task ?? throw new InvalidOperationException("InFlightEntry was not started.");

        public void Start(Func<Task<BitmapSource?>> starter)
        {
            lock (_gate)
            {
                _task ??= starter();
            }
        }

        public bool TryAcquireCaller()
        {
            lock (_gate)
            {
                if (_canceled)
                {
                    return false;
                }

                _activeCallers++;
                return true;
            }
        }

        /// <summary>Decrements active callers and cancels the underlying load if nobody is still waiting.</summary>
        public bool ReleaseCaller()
        {
            var shouldCancel = false;
            lock (_gate)
            {
                if (_activeCallers > 0)
                {
                    _activeCallers--;
                }

                if (_activeCallers == 0 && !_completed && !_canceled)
                {
                    _canceled = true;
                    shouldCancel = true;
                }
            }

            if (shouldCancel)
            {
                try
                {
                    _cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Already completed.
                }
            }

            return shouldCancel;
        }

        public void CompleteAndDisposeCts()
        {
            lock (_gate)
            {
                _completed = true;
            }

            try
            {
                _cts.Dispose();
            }
            catch
            {
                // Best effort.
            }
        }
    }

    private BitmapSource? LoadBitmap(string path, int decodeWidth)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            if (decodeWidth > 0)
            {
                image.DecodePixelWidth = decodeWidth;
            }

            image.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                image.StreamSource = stream;
                image.EndInit();
            }

            image.Freeze();
            return image;
        }
        catch (Exception ex)
        {
            _logger.Warn($"Cover decode failed for {path}: {ex.Message}");
            return null;
        }
    }

    private bool TryRemember(string key, long expectedVersion, BitmapSource? image)
    {
        var bytes = EstimateBytes(image);
        lock (_lruGate)
        {
            if (_disposed || ReadVersionLocked(key) != expectedVersion)
            {
                return false;
            }

            _images[key] = image;
            _budget.Add(key, bytes);
            var evicted = _budget.Trim();
            foreach (var stale in evicted)
            {
                _images.TryRemove(stale, out _);
            }

            return true;
        }
    }

    private void Touch(string key)
    {
        lock (_lruGate)
        {
            _budget.Touch(key);
        }
    }

    /// <summary>
    /// 估算一张位图在非托管内存里的占用（WPF 的像素缓冲区不在 GC 堆上，必须自己记账）。
    /// </summary>
    private static long EstimateBytes(BitmapSource? image)
    {
        if (image is null)
        {
            return 0;
        }

        try
        {
            var stride = ((long)image.PixelWidth * image.Format.BitsPerPixel + 7) / 8;
            return stride * image.PixelHeight + 96;
        }
        catch
        {
            return 4096;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore.
        }

        // 不在 Dispose() 中释放 _concurrency / _disposeCts：后台在途加载任务可能仍处于
        // WaitAsync / Release 清理路径上；取消 _disposeCts 即可唤醒等待者，且二者未访问
        // WaitHandle 时不持有内核句柄。
        ClearMemoryCache();
    }
}
