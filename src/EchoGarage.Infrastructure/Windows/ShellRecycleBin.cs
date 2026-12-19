using System.Runtime.InteropServices;
using EchoGarage.Core.Abstractions;

namespace EchoGarage.Infrastructure.Windows;

/// <summary>
/// 用 Shell COM 接口 <c>IFileOperation</c> + <c>FOFX_RECYCLEONDELETE</c> 把文件移到回收站（ADR-021）。
/// 相比旧式 <c>SHFileOperation</c>，<c>FOFX_RECYCLEONDELETE</c> 在回收站不可用/禁用/超限时明确失败，
/// 绝不静默退化成永久删除；同时在调用前显式拒绝 UNC 与非固定驱动器路径，并保证在 STA 线程执行。
/// </summary>
public sealed class ShellRecycleBin : IRecycleBin
{
    private static readonly Guid ClsidFileOperation = new("3ad05575-8857-4850-9277-11b85bdb8e09");
    private static readonly Guid IidFileOperation = new("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8");
    private static readonly Guid IidShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    private const uint ClsctxAll = 0x17;
    private const uint CoinitApartmentThreaded = 0x2;
    private const uint CoinitDisableOle1Dde = 0x4;
    private const int SOk = 0;
    private const int SFalse = 1;
    private const int RpcEChangedMode = unchecked((int)0x80010106);

    private const uint FofSilent = 0x0004;
    private const uint FofNoConfirmation = 0x0010;
    private const uint FofNoErrorUi = 0x0400;
    private const uint FofxRecycleOnDelete = 0x00080000;
    private const uint FofxEarlyFailure = 0x00100000;
    private const uint FofxAddUndoRecord = 0x20000000;

    private const uint RecycleOperationFlags =
        FofxRecycleOnDelete |
        FofxAddUndoRecord |
        FofNoConfirmation |
        FofSilent |
        FofNoErrorUi |
        FofxEarlyFailure;

    private readonly IAppLogger _logger;
    private readonly Func<string, DriveType>? _driveTypeResolver;

    public ShellRecycleBin(IAppLogger logger)
        : this(logger, null)
    {
    }

    internal ShellRecycleBin(IAppLogger logger, Func<string, DriveType>? driveTypeResolver)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _driveTypeResolver = driveTypeResolver;
    }

    public bool[] TryDeleteBatch(IReadOnlyList<string> paths)
    {
        var results = new bool[paths.Count];
        if (paths.Count == 0)
        {
            return results;
        }

        var validIndices = new List<int>(paths.Count);
        var validPaths = new List<string>(paths.Count);
        for (var i = 0; i < paths.Count; i++)
        {
            var path = paths[i];
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(path);
            }
            catch (Exception ex)
            {
                _logger.Warn($"回收站删除跳过：路径无效 path={path} error={ex.Message}");
                continue;
            }

            if (!IsRecyclablePath(fullPath, out var rejectReason))
            {
                _logger.Warn(rejectReason!);
                continue;
            }

            if (!File.Exists(fullPath))
            {
                _logger.Warn($"回收站删除跳过：文件不存在 {fullPath}");
                continue;
            }

            validIndices.Add(i);
            validPaths.Add(fullPath);
        }

        if (validPaths.Count == 0)
        {
            return results;
        }

        try
        {
            var batchResults = ExecuteBatchOnStaThread(validPaths);
            for (var i = 0; i < validIndices.Count; i++)
            {
                results[validIndices[i]] = batchResults[i];
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"批量回收站删除异常 count={validPaths.Count} error={ex.Message}");
        }

        return results;
    }

    public bool TryDelete(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex)
        {
            _logger.Warn($"回收站删除跳过：路径无效 path={path} error={ex.Message}");
            return false;
        }

        if (!IsRecyclablePath(fullPath, out var rejectReason))
        {
            _logger.Warn(rejectReason!);
            return false;
        }

        if (!File.Exists(fullPath))
        {
            _logger.Warn($"回收站删除跳过：文件不存在 {fullPath}");
            return false;
        }

        try
        {
            return ExecuteOnStaThread(fullPath);
        }
        catch (Exception ex)
        {
            _logger.Warn($"回收站删除异常 path={fullPath} error={ex.Message}");
            return false;
        }
    }

    private bool IsRecyclablePath(string fullPath, out string? rejectReason)
    {
        var pathForDrive = fullPath;
        if (fullPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            rejectReason = $"回收站删除拒绝：不支持网络/UNC 路径，已中止以防永久删除 {fullPath}";
            return false;
        }

        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            if (fullPath.Length >= 6 && char.IsAsciiLetter(fullPath[4]) && fullPath[5] == ':')
            {
                pathForDrive = fullPath[4..];
            }
            else
            {
                rejectReason = $"回收站删除拒绝：不支持设备路径，已中止以防永久删除 {fullPath}";
                return false;
            }
        }
        else if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            rejectReason = $"回收站删除拒绝：不支持网络/UNC 路径，已中止以防永久删除 {fullPath}";
            return false;
        }

        var root = Path.GetPathRoot(pathForDrive);
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
        {
            rejectReason = $"回收站删除拒绝：无法识别本地驱动器根路径，已中止以防永久删除 {fullPath}";
            return false;
        }

        DriveType driveType;
        try
        {
            driveType = _driveTypeResolver is not null
                ? _driveTypeResolver(root)
                : new DriveInfo(root).DriveType;
        }
        catch (Exception ex)
        {
            rejectReason = $"回收站删除拒绝：无法查询驱动器类型 root={root} error={ex.Message}";
            return false;
        }

        if (driveType is DriveType.Network or DriveType.Removable or DriveType.CDRom ||
            driveType != DriveType.Fixed)
        {
            rejectReason = $"回收站删除拒绝：驱动器类型 {driveType} 不支持回收站，已中止以防永久删除 {fullPath}";
            return false;
        }

        rejectReason = null;
        return true;
    }

    private bool[] ExecuteBatchOnStaThread(IReadOnlyList<string> fullPaths)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA &&
            TryExecuteBatchOnCurrentStaThread(fullPaths, out var directResults))
        {
            return directResults;
        }

        var results = new bool[fullPaths.Count];
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                _ = TryExecuteBatchOnCurrentStaThread(fullPaths, out results);
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        })
        {
            IsBackground = true,
            Name = "ShellRecycleBin-Batch-STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured is not null)
        {
            throw captured;
        }

        return results;
    }

    private bool TryExecuteBatchOnCurrentStaThread(IReadOnlyList<string> fullPaths, out bool[] results)
    {
        results = new bool[fullPaths.Count];
        var coInitHr = CoInitializeEx(IntPtr.Zero, CoinitApartmentThreaded | CoinitDisableOle1Dde);
        if (coInitHr == RpcEChangedMode)
        {
            return false;
        }

        if (coInitHr < 0)
        {
            _logger.Warn($"批量回收站删除失败：COM STA 初始化失败 count={fullPaths.Count} hr=0x{coInitHr:X8}");
            return true;
        }

        var shouldUninitialize = coInitHr is SOk or SFalse;
        try
        {
            // 复用单一 STA 线程与单次 COM 初始化逐条执行 IFileOperation，既避免每文件起一条线程的开销，
            // 又确保单个被占用的文件不会连累同批其它有效文件。
            for (var i = 0; i < fullPaths.Count; i++)
            {
                try
                {
                    results[i] = DeleteViaFileOperation(fullPaths[i]);
                }
                catch (Exception ex)
                {
                    _logger.Warn($"回收站删除异常 path={fullPaths[i]} error={ex.Message}");
                }
            }

            return true;
        }
        finally
        {
            if (shouldUninitialize)
            {
                CoUninitialize();
            }
        }
    }

    private bool ExecuteOnStaThread(string fullPath)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA &&
            TryExecuteOnCurrentStaThread(fullPath, out var directResult))
        {
            return directResult;
        }

        var result = false;
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                _ = TryExecuteOnCurrentStaThread(fullPath, out result);
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        })
        {
            IsBackground = true,
            Name = "ShellRecycleBin-STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured is not null)
        {
            throw captured;
        }

        return result;
    }

    private bool TryExecuteOnCurrentStaThread(string fullPath, out bool succeeded)
    {
        succeeded = false;
        var coInitHr = CoInitializeEx(IntPtr.Zero, CoinitApartmentThreaded | CoinitDisableOle1Dde);
        if (coInitHr == RpcEChangedMode)
        {
            // 当前线程实际已在 MTA 模式初始化 COM，改由独立 STA 线程执行。
            return false;
        }

        if (coInitHr < 0)
        {
            _logger.Warn($"回收站删除失败：COM STA 初始化失败 path={fullPath} hr=0x{coInitHr:X8}");
            return true;
        }

        var shouldUninitialize = coInitHr is SOk or SFalse;
        try
        {
            succeeded = DeleteViaFileOperation(fullPath);
            return true;
        }
        finally
        {
            if (shouldUninitialize)
            {
                CoUninitialize();
            }
        }
    }

    private bool DeleteViaFileOperation(string fullPath)
    {
        IntPtr shellItem = IntPtr.Zero;
        IntPtr fileOp = IntPtr.Zero;
        try
        {
            var parsingPath = fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) && fullPath.Length < 260
                ? fullPath[4..]
                : fullPath;

            var iidShellItem = IidShellItem;
            var hr = SHCreateItemFromParsingName(parsingPath, IntPtr.Zero, ref iidShellItem, out shellItem);
            if (hr < 0 || shellItem == IntPtr.Zero)
            {
                _logger.Warn($"回收站删除失败：SHCreateItemFromParsingName 失败 path={fullPath} hr=0x{hr:X8}");
                return false;
            }

            var clsidFileOp = ClsidFileOperation;
            var iidFileOp = IidFileOperation;
            hr = CoCreateInstance(ref clsidFileOp, IntPtr.Zero, ClsctxAll, ref iidFileOp, out fileOp);
            if (hr < 0 || fileOp == IntPtr.Zero)
            {
                _logger.Warn($"回收站删除失败：创建 IFileOperation 失败 path={fullPath} hr=0x{hr:X8}");
                return false;
            }

            hr = InvokeSetOperationFlags(fileOp, RecycleOperationFlags);
            if (hr < 0)
            {
                _logger.Warn($"回收站删除失败：SetOperationFlags 失败 path={fullPath} hr=0x{hr:X8}");
                return false;
            }

            hr = InvokeDeleteItem(fileOp, shellItem, IntPtr.Zero);
            if (hr < 0)
            {
                _logger.Warn($"回收站删除失败：DeleteItem 失败 path={fullPath} hr=0x{hr:X8}");
                return false;
            }

            hr = InvokePerformOperations(fileOp);
            if (hr < 0)
            {
                _logger.Warn($"回收站删除失败：PerformOperations 失败 path={fullPath} hr=0x{hr:X8}");
                return false;
            }

            var abortedHr = InvokeGetAnyOperationsAborted(fileOp, out var aborted);
            if (abortedHr < 0 || aborted != 0 || File.Exists(fullPath))
            {
                _logger.Warn(
                    $"回收站删除失败 path={fullPath} abortedHr=0x{abortedHr:X8} aborted={aborted} stillExists={File.Exists(fullPath)}");
                return false;
            }

            return true;
        }
        finally
        {
            ReleaseCom(ref fileOp);
            ReleaseCom(ref shellItem);
        }
    }

    private static unsafe int InvokeSetOperationFlags(IntPtr fileOp, uint flags)
    {
        var vtable = *(nint**)fileOp;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, int>)vtable[5];
        return fn(fileOp, flags);
    }

    private static unsafe int InvokeDeleteItem(IntPtr fileOp, IntPtr shellItem, IntPtr sink)
    {
        var vtable = *(nint**)fileOp;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)vtable[18];
        return fn(fileOp, shellItem, sink);
    }

    private static unsafe int InvokePerformOperations(IntPtr fileOp)
    {
        var vtable = *(nint**)fileOp;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtable[21];
        return fn(fileOp);
    }

    private static unsafe int InvokeGetAnyOperationsAborted(IntPtr fileOp, out int aborted)
    {
        var vtable = *(nint**)fileOp;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtable[22];
        int value = 0;
        var hr = fn(fileOp, &value);
        aborted = value;
        return hr;
    }

    private static void ReleaseCom(ref IntPtr comPtr)
    {
        if (comPtr != IntPtr.Zero)
        {
            Marshal.Release(comPtr);
            comPtr = IntPtr.Zero;
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        out IntPtr ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        ref Guid riid,
        out IntPtr ppv);
}
