using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.Infrastructure.Library;

/// <summary>
/// Watches every library folder recursively and reports raw add/update/delete events.
/// Debouncing and indexing belong to the consumer, so bursts of events from a single
/// copy operation collapse into one rescan.
/// </summary>
public sealed class LibraryFileWatcher : IFileWatcherService
{
    private readonly IAppLogger _logger;
    private readonly object _gate = new();
    private readonly List<FileSystemWatcher> _watchers = [];

    public LibraryFileWatcher(IAppLogger logger)
    {
        _logger = logger;
    }

    public event EventHandler<LibraryTrackChangedEventArgs>? Changed;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _watchers.Count > 0;
            }
        }
    }

    public void Start(IReadOnlyList<LibraryFolder> folders)
    {
        Stop();
        lock (_gate)
        {
            foreach (var folder in folders)
            {
                if (!Directory.Exists(folder.Path))
                {
                    _logger.Warn($"Library folder does not exist and cannot be watched: {folder.Path}");
                    continue;
                }

                FileSystemWatcher? watcher = null;
                try
                {
                    watcher = new FileSystemWatcher(folder.Path)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                                       NotifyFilters.LastWrite | NotifyFilters.Size,
                        InternalBufferSize = 64 * 1024,
                        Filter = "*.*"
                    };

                    watcher.Created += (_, e) => OnCreated(folder.Path, e);
                    watcher.Changed += (_, e) => OnChanged(folder.Path, e);
                    watcher.Deleted += (_, e) => OnDeleted(folder.Path, e);
                    watcher.Renamed += (_, e) => OnRenamed(folder.Path, e);
                    watcher.Error += (_, e) => OnError(folder.Path, e);
                    watcher.EnableRaisingEvents = true;
                    _watchers.Add(watcher);
                    watcher = null;
                    _logger.Info($"Watching library folder: {folder.Path}");
                }
                catch (Exception ex)
                {
                    watcher?.Dispose();
                    _logger.Error($"Failed to watch folder {folder.Path}", ex);
                }
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            foreach (var watcher in _watchers)
            {
                try
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.Dispose();
                }
                catch (Exception ex)
                {
                    _logger.Debug($"Watcher dispose error: {ex.Message}");
                }
            }

            _watchers.Clear();
        }
    }

    public void Dispose() => Stop();

    private void OnCreated(string rootFolder, FileSystemEventArgs e)
    {
        if (IsInternalTempFile(e.FullPath) || HasReparsePointAncestor(rootFolder, e.FullPath))
        {
            return;
        }

        if (Directory.Exists(e.FullPath))
        {
            if (IsReparsePoint(e.FullPath))
            {
                return;
            }

            RaiseEvent(LibraryChangeKind.DirectoryChanged, rootFolder);
            return;
        }

        RaiseFile(e.FullPath, TrackChangeReason.Created);
    }

    private void OnChanged(string rootFolder, FileSystemEventArgs e)
    {
        if (IsInternalTempFile(e.FullPath) || HasReparsePointAncestor(rootFolder, e.FullPath))
        {
            return;
        }

        if (Directory.Exists(e.FullPath))
        {
            return;
        }

        RaiseFile(e.FullPath, TrackChangeReason.Changed);
    }

    private void OnDeleted(string rootFolder, FileSystemEventArgs e)
    {
        if (IsInternalTempFile(e.FullPath) || HasReparsePointAncestor(rootFolder, e.FullPath))
        {
            return;
        }

        if (PathUtil.IsSupportedAudio(e.FullPath))
        {
            RaiseFile(e.FullPath, TrackChangeReason.Deleted);
            return;
        }

        // 目录删除在事件触发时路径已不存在且可能带点号（如 "Album v1.0"）；先作为目录变更上报，
        // 由消费端查询库中该前缀下是否有曲目后再决定是否补扫。
        RaiseEvent(LibraryChangeKind.DirectoryChanged, e.FullPath);
    }

    internal void OnRenamed(string rootFolder, RenamedEventArgs e)
    {
        if (HasReparsePointAncestor(rootFolder, e.FullPath) && HasReparsePointAncestor(rootFolder, e.OldFullPath))
        {
            return;
        }

        if (Directory.Exists(e.FullPath))
        {
            if (IsReparsePoint(e.FullPath))
            {
                return;
            }

            RaiseEvent(LibraryChangeKind.DirectoryChanged, rootFolder);
            return;
        }

        if (!IsInternalTempFile(e.OldFullPath) &&
            !IsInternalTempFile(e.FullPath) &&
            !PathUtil.IsSupportedAudio(e.OldFullPath) &&
            !PathUtil.IsSupportedAudio(e.FullPath) &&
            !File.Exists(e.FullPath))
        {
            // 目录改名后迅速被删除/移走时，Directory.Exists(e.FullPath) 已为 false；
            // 上报旧目录路径作为目录变更，由消费端补扫清理。
            RaiseEvent(LibraryChangeKind.DirectoryChanged, e.OldFullPath);
            return;
        }

        if (!IsInternalTempFile(e.OldFullPath))
        {
            RaiseFile(e.OldFullPath, TrackChangeReason.Deleted);
        }

        if (!IsInternalTempFile(e.FullPath))
        {
            RaiseFile(e.FullPath, TrackChangeReason.Created);
        }
    }

    private void OnError(string rootFolder, ErrorEventArgs e)
    {
        _logger.Warn($"File watcher error ({rootFolder}): {e.GetException().Message}");
        RaiseEvent(LibraryChangeKind.Overflow, rootFolder);
    }

    internal static bool IsInternalTempFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var fileName = System.IO.Path.GetFileName(path);
        return fileName.Contains(".echogarage-", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 与 <see cref="LibraryScanner"/> 保持一致：忽略位于符号链接 / 联接点目录之下的变更事件，
    /// 避免扫描器跳过该目录、监听器却把其中的文件按单文件入库。
    /// </summary>
    private static bool HasReparsePointAncestor(string rootFolder, string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(rootFolder))
        {
            return false;
        }

        try
        {
            var normalizedRoot = rootFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var dir = Path.GetDirectoryName(fullPath);
            while (!string.IsNullOrEmpty(dir) &&
                   dir.Length > normalizedRoot.Length &&
                   dir.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                if (Directory.Exists(dir) && IsReparsePoint(dir))
                {
                    return true;
                }

                dir = Path.GetDirectoryName(dir);
            }
        }
        catch
        {
            // Ignore transient path inspection errors.
        }

        return false;
    }

    private void RaiseFile(string path, TrackChangeReason reason)
    {
        if (IsInternalTempFile(path) || !PathUtil.IsSupportedAudio(path))
        {
            return;
        }

        var kind = reason switch
        {
            TrackChangeReason.Created => LibraryChangeKind.Added,
            TrackChangeReason.Deleted => LibraryChangeKind.Removed,
            _ => LibraryChangeKind.Updated
        };
        RaiseEvent(kind, path);
    }

    private void RaiseEvent(LibraryChangeKind kind, string path)
    {
        try
        {
            Changed?.Invoke(this, new LibraryTrackChangedEventArgs
            {
                Kind = kind,
                Path = path
            });
        }
        catch (Exception ex)
        {
            _logger.Error("Watcher handler failed", ex);
        }
    }

    private enum TrackChangeReason
    {
        Created,
        Changed,
        Deleted
    }
}
