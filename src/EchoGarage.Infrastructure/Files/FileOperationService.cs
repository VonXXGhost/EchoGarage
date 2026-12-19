using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Windows;

namespace EchoGarage.Infrastructure.Files;

/// <summary>
/// 复制 / 移动 / 删除到回收站（ADR-021）。文件 IO 放在线程池执行，UI 线程只处理结果；
/// 目标目录不存在时自动创建，同名文件追加 “ (2)” 等序号，绝不覆盖。
/// </summary>
public sealed class FileOperationService : IFileOperationService
{
    private readonly IAppLogger _logger;
    private readonly IRecycleBin _recycleBin;
    private readonly Func<string, string, bool> _isSameVolume;

    public FileOperationService(IAppLogger logger, IRecycleBin? recycleBin = null)
        : this(logger, recycleBin, null)
    {
    }

    internal FileOperationService(
        IAppLogger logger,
        IRecycleBin? recycleBin,
        Func<string, string, bool>? isSameVolume)
    {
        _logger = logger;
        _recycleBin = recycleBin ?? new ShellRecycleBin(logger);
        _isSameVolume = isSameVolume ?? DefaultIsSameVolume;
    }

    private static bool DefaultIsSameVolume(string sourcePath, string targetPath) =>
        string.Equals(Path.GetPathRoot(sourcePath), Path.GetPathRoot(targetPath), StringComparison.OrdinalIgnoreCase);

    public Task<FileOperationResult> CopyAsync(
        IReadOnlyList<string> sourceFiles,
        string destinationDirectory,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Transfer(sourceFiles, destinationDirectory, move: false, cancellationToken), cancellationToken);

    public Task<FileOperationResult> MoveAsync(
        IReadOnlyList<string> sourceFiles,
        string destinationDirectory,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Transfer(sourceFiles, destinationDirectory, move: true, cancellationToken), cancellationToken);

    public Task<FileOperationResult> DeleteToRecycleBinAsync(
        IReadOnlyList<string> sourceFiles,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => DeleteToRecycleBin(sourceFiles, cancellationToken), cancellationToken);

    private FileOperationResult Transfer(
        IReadOnlyList<string> sourceFiles,
        string destinationDirectory,
        bool move,
        CancellationToken cancellationToken)
    {
        var items = new List<FileOperationItem>(sourceFiles.Count);
        string? destination;
        try
        {
            destination = PathUtil.Normalize(destinationDirectory);
        }
        catch (Exception ex)
        {
            _logger.Warn($"文件操作目标目录无效 path={destinationDirectory} error={ex.Message}");
            return new FileOperationResult(sourceFiles
                .Select(path => FileOperationItem.Failure(path, "目标目录无效"))
                .ToList());
        }

        try
        {
            Directory.CreateDirectory(destination);
        }
        catch (Exception ex)
        {
            _logger.Warn($"创建目标目录失败 path={destination} error={ex.Message}");
            return new FileOperationResult(sourceFiles
                .Select(path => FileOperationItem.Failure(path, "无法创建目标目录"))
                .ToList());
        }

        foreach (var sourceFile in sourceFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(sourceFile))
            {
                continue;
            }

            try
            {
                items.Add(move ? MoveOne(sourceFile, destination) : CopyOne(sourceFile, destination));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Warn($"{(move ? "移动" : "复制")}文件失败 source={sourceFile} dest={destination} error={ex.Message}");
                items.Add(FileOperationItem.Failure(sourceFile, ex.Message));
            }
        }

        _logger.Info($"文件{(move ? "移动" : "复制")}完成 dest={destination} " +
                     $"ok={items.Count(i => i.Succeeded)} failed={items.Count(i => !i.Succeeded)}");
        return new FileOperationResult(items);
    }

    private FileOperationItem CopyOne(string sourceFile, string destinationDirectory)
    {
        if (!File.Exists(sourceFile))
        {
            return FileOperationItem.Failure(sourceFile, "源文件不存在");
        }

        if (FileOperationPlanner.IsSameDirectory(destinationDirectory, sourceFile))
        {
            return FileOperationItem.Failure(sourceFile, "源文件已在该目录中");
        }

        var target = FileOperationPlanner.ResolveTargetPath(destinationDirectory, sourceFile, File.Exists);
        File.Copy(sourceFile, target, overwrite: false);
        return FileOperationItem.Success(sourceFile, target);
    }

    private FileOperationItem MoveOne(string sourceFile, string destinationDirectory)
    {
        if (!File.Exists(sourceFile))
        {
            return FileOperationItem.Failure(sourceFile, "源文件不存在");
        }

        if (FileOperationPlanner.IsSameDirectory(destinationDirectory, sourceFile))
        {
            return FileOperationItem.Failure(sourceFile, "源文件已在该目录中");
        }

        var target = FileOperationPlanner.ResolveTargetPath(destinationDirectory, sourceFile, File.Exists);
        if (_isSameVolume(sourceFile, target))
        {
            try
            {
                File.Move(sourceFile, target);
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) == 17)
            {
                // ERROR_NOT_SAME_DEVICE：同盘符下的挂载点/联接点可能跨物理卷，回退到复制+删除。
                MoveAcrossVolumes(sourceFile, target);
            }
        }
        else
        {
            MoveAcrossVolumes(sourceFile, target);
        }

        return FileOperationItem.Success(sourceFile, target);
    }

    private void MoveAcrossVolumes(string sourceFile, string target)
    {
        // 跨卷移动：File.Move 只允许同卷重命名，退化为复制 + 删除源文件。
        var sourceAttributes = File.GetAttributes(sourceFile);
        var wasReadOnly = (sourceAttributes & FileAttributes.ReadOnly) != 0;
        var clearedSourceReadOnly = false;
        File.Copy(sourceFile, target, overwrite: false);
        try
        {
            if (wasReadOnly)
            {
                File.SetAttributes(sourceFile, sourceAttributes & ~FileAttributes.ReadOnly);
                clearedSourceReadOnly = true;
            }

            File.Delete(sourceFile);
        }
        catch
        {
            if (clearedSourceReadOnly)
            {
                try
                {
                    if (File.Exists(sourceFile))
                    {
                        File.SetAttributes(sourceFile, sourceAttributes);
                    }
                }
                catch (Exception restoreEx)
                {
                    _logger.Warn($"跨卷移动回滚恢复源文件只读属性失败 source={sourceFile} error={restoreEx.Message}");
                }
            }

            try
            {
                if (File.Exists(target))
                {
                    ClearReadOnlyIfSet(target);
                    File.Delete(target);
                }
            }
            catch (Exception rollbackEx)
            {
                _logger.Warn($"跨卷移动回滚删除目标文件失败 target={target} error={rollbackEx.Message}");
            }

            throw;
        }
    }

    private static void ClearReadOnlyIfSet(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }
    }

    private FileOperationResult DeleteToRecycleBin(IReadOnlyList<string> sourceFiles, CancellationToken cancellationToken)
    {
        var items = new List<FileOperationItem>(sourceFiles.Count);
        var existingIndices = new List<int>(sourceFiles.Count);
        var existingPaths = new List<string>(sourceFiles.Count);

        foreach (var sourceFile in sourceFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(sourceFile))
            {
                continue;
            }

            if (!File.Exists(sourceFile))
            {
                items.Add(FileOperationItem.Failure(sourceFile, "文件不存在"));
                continue;
            }

            existingIndices.Add(items.Count);
            existingPaths.Add(sourceFile);
            items.Add(null!);
        }

        if (existingPaths.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (existingPaths.Count == 1)
            {
                var path = existingPaths[0];
                try
                {
                    items[existingIndices[0]] = _recycleBin.TryDelete(path)
                        ? FileOperationItem.Success(path, path)
                        : FileOperationItem.Failure(path, "无法移到回收站（文件可能被其他程序占用）");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.Warn($"删除到回收站失败 path={path} error={ex.Message}");
                    items[existingIndices[0]] = FileOperationItem.Failure(path, ex.Message);
                }
            }
            else
            {
                var results = _recycleBin.TryDeleteBatch(existingPaths);
                for (var i = 0; i < existingPaths.Count; i++)
                {
                    var path = existingPaths[i];
                    var ok = i < results.Length && results[i];
                    items[existingIndices[i]] = ok
                        ? FileOperationItem.Success(path, path)
                        : FileOperationItem.Failure(path, "无法移到回收站（文件可能被其他程序占用）");
                }
            }
        }

        _logger.Info($"删除到回收站完成 ok={items.Count(i => i.Succeeded)} failed={items.Count(i => !i.Succeeded)}");
        return new FileOperationResult(items);
    }
}
