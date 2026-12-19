using System.Diagnostics;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace EchoGarage.Infrastructure.Audio;

/// <summary>
/// 管理 Beat This! ONNX Runtime 会话生命周期（ADR-034 §6）：
/// <list type="bullet">
/// <item>严格懒加载：构造时不接触任何 ONNX / DirectML 原生 DLL，启动耗时与非 BPM 内存/显存增量为 0。</item>
/// <item>DirectML GPU 优先（DX12 全厂商 N/A/I），锁定静态时间维 <c>frames=1500</c> 避免反复编译 Shader；
/// 不可用或运行时异常自动无缝回退 CPU EP。</item>
/// <item>空闲自动卸载：测完后默认 60 秒无新请求自动 <c>Dispose()</c> 释放显存与原生堆；设为 0 时测完立即释放。</item>
/// </list>
/// </summary>
internal sealed class OnnxBeatThisSessionHost : IDisposable
{
    public const int ChunkFrames = 1500; // 30.0 s @ 50 fps（Beat This! 官方最大静态块）
    private const string InputTensorName = "mel";
    private const string OutputBeatName = "beat_logits";
    private const string DynamicFramesDimName = "frames";

    private readonly IAppLogger _logger;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private SessionSlot? _sessionSlot;
    private string? _loadedModelPath;
    private bool _loadedWithGpu;
    private string _executionProvider = "CPU";
    private Timer? _idleTimer;
    private int _activeRuns;
    private bool _unloadRequested;
    private bool _disposed;

    private sealed class SessionSlot(InferenceSession session)
    {
        public InferenceSession Session { get; } = session;
        public int ActiveUsers;
        public bool RetireRequested;
    }

    public OnnxBeatThisSessionHost(IAppLogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>仅测试注入：替换推理执行逻辑以验证并发 Unload/Dispose 不阻塞且延迟回收。</summary>
    internal Func<string, bool, float[], (float[] BeatLogits, string ExecutionProvider)>? ExecuteOverrideForTesting { get; set; }

    /// <summary>仅测试观测：会话在延迟卸载/释放阶段被回收时回调。</summary>
    internal Action? OnDeferredUnloadForTesting { get; set; }

    internal int ActiveRunCount
    {
        get
        {
            lock (_gate)
            {
                return _activeRuns;
            }
        }
    }

    internal bool IsUnloadPending
    {
        get
        {
            lock (_gate)
            {
                return _unloadRequested;
            }
        }
    }

    public string CurrentExecutionProvider
    {
        get
        {
            lock (_gate)
            {
                return _executionProvider;
            }
        }
    }

    public bool IsLoaded
    {
        get
        {
            lock (_gate)
            {
                return _sessionSlot is not null;
            }
        }
    }

    /// <summary>
    /// 对单个固定 1500×128（float32）梅尔谱块执行推理，返回 1500 帧 <c>beat_logits</c>。
    /// 推理与会话创建均在 <c>_gate</c> 外执行，使 <see cref="Unload"/> / <see cref="Dispose"/> 绝不阻塞调用线程；
    /// 若推理期间收到卸载/释放请求，将在最后一个活动推理退出时自动回收会话；每个会话实例按独立引用计数回收，
    /// 并发替换或 GPU→CPU 回退绝不会提前释放其他线程正在执行的原生 <c>OrtSession</c>。
    /// </summary>
    public (float[] BeatLogits, string ExecutionProvider) RunChunk(
        string modelPath,
        bool preferGpu,
        float[] melBuffer1500x128)
    {
        ArgumentNullException.ThrowIfNull(melBuffer1500x128);
        if (melBuffer1500x128.Length != ChunkFrames * MelSpectrogramMath.NumMels)
        {
            throw new ArgumentException($"梅尔块大小必须为 {ChunkFrames * MelSpectrogramMath.NumMels}。", nameof(melBuffer1500x128));
        }

        SessionSlot? slot;
        string executionProvider;
        bool usingGpu;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            CancelIdleTimerLocked();
            // 仅在没有并发活跃推理时清除历史卸载标记；若已有活跃推理且用户刚点过卸载，不能吞掉该请求。
            if (_activeRuns == 0)
            {
                _unloadRequested = false;
            }

            _activeRuns++;
            if (_sessionSlot is not null &&
                string.Equals(_loadedModelPath, modelPath, StringComparison.OrdinalIgnoreCase) &&
                _loadedWithGpu == preferGpu)
            {
                slot = _sessionSlot;
                slot.ActiveUsers++;
                executionProvider = _executionProvider;
                usingGpu = _loadedWithGpu;
            }
            else
            {
                slot = null;
                executionProvider = _executionProvider;
                usingGpu = preferGpu;
            }
        }

        try
        {
            if (ExecuteOverrideForTesting is { } testOverride)
            {
                return testOverride(modelPath, preferGpu, melBuffer1500x128);
            }

            if (slot is null)
            {
                _initGate.Wait();
                try
                {
                    lock (_gate)
                    {
                        ObjectDisposedException.ThrowIf(_disposed, this);
                        if (_unloadRequested)
                        {
                            throw new OperationCanceledException("BPM ONNX 会话在初始化期间被卸载。");
                        }

                        if (_sessionSlot is not null &&
                            string.Equals(_loadedModelPath, modelPath, StringComparison.OrdinalIgnoreCase) &&
                            _loadedWithGpu == preferGpu)
                        {
                            slot = _sessionSlot;
                            slot.ActiveUsers++;
                            executionProvider = _executionProvider;
                            usingGpu = _loadedWithGpu;
                        }
                    }

                    if (slot is null)
                    {
                        var (created, loadedGpu, ep) = CreateSession(modelPath, preferGpu);
                        var createdSlot = new SessionSlot(created);
                        InferenceSession? replacedToDispose = null;
                        bool disposeCreatedImmediately = false;
                        lock (_gate)
                        {
                            if (_disposed || _unloadRequested)
                            {
                                disposeCreatedImmediately = true;
                            }
                            else
                            {
                                replacedToDispose = RetireSlotLocked(_sessionSlot);
                                _sessionSlot = createdSlot;
                                _loadedModelPath = modelPath;
                                _loadedWithGpu = loadedGpu;
                                _executionProvider = ep;
                                createdSlot.ActiveUsers++;
                                slot = createdSlot;
                                usingGpu = loadedGpu;
                                executionProvider = ep;
                            }
                        }

                        DisposeSessionQuietly(replacedToDispose);
                        if (disposeCreatedImmediately)
                        {
                            DisposeSessionQuietly(created);
                            ObjectDisposedException.ThrowIf(_disposed, this);
                            throw new OperationCanceledException("BPM ONNX 会话在初始化期间被卸载。");
                        }
                    }
                }
                finally
                {
                    _initGate.Release();
                }
            }

            try
            {
                var logits = Execute(slot!.Session, melBuffer1500x128);
                return (logits, executionProvider);
            }
            catch (Exception ex) when (usingGpu)
            {
                // 显卡驱动 TDR / 设备重置或算子在特定旧驱动下不支持：先检查是否已卸载/释放，再回退 CPU 重试一次。
                ReleaseSlot(slot);
                slot = null;

                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (_unloadRequested)
                    {
                        throw new OperationCanceledException("BPM ONNX 会话在回退重试期间被卸载。");
                    }
                }

                _logger.Warn($"DirectML BPM inference failed ({ex.Message}); retrying on CPU EP.");
                var (cpuSession, _, cpuEp) = CreateSession(modelPath, preferGpu: false);
                var cpuSlot = new SessionSlot(cpuSession);
                InferenceSession? oldGpuToDispose = null;
                bool disposeCpuImmediately = false;
                lock (_gate)
                {
                    if (_disposed || _unloadRequested)
                    {
                        disposeCpuImmediately = true;
                    }
                    else
                    {
                        oldGpuToDispose = RetireSlotLocked(_sessionSlot);
                        _sessionSlot = cpuSlot;
                        _loadedModelPath = modelPath;
                        _loadedWithGpu = false;
                        _executionProvider = cpuEp;
                        cpuSlot.ActiveUsers++;
                        slot = cpuSlot;
                        executionProvider = cpuEp;
                    }
                }

                DisposeSessionQuietly(oldGpuToDispose);
                if (disposeCpuImmediately)
                {
                    DisposeSessionQuietly(cpuSession);
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    throw new OperationCanceledException("BPM ONNX 会话在回退重试期间被卸载。");
                }

                var logits = Execute(cpuSlot.Session, melBuffer1500x128);
                return (logits, cpuEp);
            }
        }
        finally
        {
            InferenceSession? slotToDispose = null;
            InferenceSession? deferredHostToDispose = null;
            bool deferredCleanupRan = false;
            bool loggedUnload = false;
            lock (_gate)
            {
                if (slot is not null)
                {
                    slot.ActiveUsers--;
                    if (slot.ActiveUsers <= 0 && slot.RetireRequested)
                    {
                        slotToDispose = slot.Session;
                    }
                }

                _activeRuns--;
                if (_activeRuns == 0 && (_disposed || _unloadRequested))
                {
                    deferredCleanupRan = true;
                    var detached = DetachSessionLocked();
                    if (!ReferenceEquals(detached, slotToDispose))
                    {
                        deferredHostToDispose = detached;
                    }

                    loggedUnload = !_disposed && _unloadRequested && (slotToDispose is not null || deferredHostToDispose is not null);
                    _unloadRequested = false;
                }
            }

            DisposeSessionQuietly(slotToDispose);
            DisposeSessionQuietly(deferredHostToDispose);
            if (deferredCleanupRan)
            {
                OnDeferredUnloadForTesting?.Invoke();
            }

            if (loggedUnload)
            {
                _logger.Info("BPM ONNX session unloaded after active run finished.");
            }
        }
    }

    private void ReleaseSlot(SessionSlot? slot)
    {
        if (slot is null)
        {
            return;
        }

        InferenceSession? toDispose = null;
        lock (_gate)
        {
            slot.ActiveUsers--;
            if (slot.ActiveUsers <= 0 && slot.RetireRequested)
            {
                toDispose = slot.Session;
            }
        }

        DisposeSessionQuietly(toDispose);
    }

    private static InferenceSession? RetireSlotLocked(SessionSlot? slot)
    {
        if (slot is null)
        {
            return null;
        }

        slot.RetireRequested = true;
        return slot.ActiveUsers <= 0 ? slot.Session : null;
    }

    /// <summary>一次完整曲目分析结束后调度空闲释放（0 秒表示立刻 Dispose 释放显存/内存）。</summary>
    public void NotifyAnalysisFinished(int idleUnloadSeconds)
    {
        InferenceSession? toDispose = null;
        lock (_gate)
        {
            if (_disposed || _sessionSlot is null)
            {
                return;
            }

            if (idleUnloadSeconds <= 0)
            {
                CancelIdleTimerLocked();
                if (_activeRuns > 0)
                {
                    _unloadRequested = true;
                    return;
                }

                toDispose = DetachSessionLocked();
            }
            else
            {
                CancelIdleTimerLocked();
                _idleTimer = new Timer(
                    static state => ((OnnxBeatThisSessionHost)state!).OnIdleTimerElapsed(),
                    this,
                    TimeSpan.FromSeconds(idleUnloadSeconds),
                    Timeout.InfiniteTimeSpan);
                return;
            }
        }

        if (toDispose is not null)
        {
            DisposeSessionQuietly(toDispose);
            _logger.Debug("BPM ONNX session released immediately after analysis.");
        }
    }

    /// <summary>主动释放当前会话（设置切换模型/关闭 GPU 或用户手动释放时调用）。不阻塞正在进行的推理。</summary>
    public void Unload()
    {
        InferenceSession? toDispose = null;
        lock (_gate)
        {
            CancelIdleTimerLocked();
            if (_activeRuns > 0)
            {
                _unloadRequested = true;
                return;
            }

            toDispose = DetachSessionLocked();
        }

        if (toDispose is not null)
        {
            DisposeSessionQuietly(toDispose);
            _logger.Info("BPM ONNX session unloaded.");
        }
    }

    public void Dispose()
    {
        InferenceSession? toDispose = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CancelIdleTimerLocked();
            if (_activeRuns > 0)
            {
                _unloadRequested = true;
                return;
            }

            toDispose = DetachSessionLocked();
        }

        DisposeSessionQuietly(toDispose);
    }

    private void OnIdleTimerElapsed()
    {
        InferenceSession? toDispose = null;
        lock (_gate)
        {
            if (_disposed || _activeRuns > 0)
            {
                return;
            }

            CancelIdleTimerLocked();
            toDispose = DetachSessionLocked();
        }

        if (toDispose is not null)
        {
            DisposeSessionQuietly(toDispose);
            _logger.Info("BPM ONNX session auto-unloaded after idle timeout (RAM/VRAM released).");
        }
    }

    private (InferenceSession Session, bool LoadedWithGpu, string ExecutionProvider) CreateSession(
        string modelPath,
        bool preferGpu)
    {
        var sw = Stopwatch.StartNew();
        if (preferGpu)
        {
            try
            {
                using var options = CreateBaseOptions();
                options.AppendExecutionProvider_DML(0);
                options.AppendExecutionProvider_CPU();
                var gpuSession = new InferenceSession(modelPath, options);
                const string gpuEp = "DirectML (GPU)";
                _logger.Info(
                    $"BPM ONNX session initialized: model={Path.GetFileName(modelPath)}, ep={gpuEp}, loadMs={sw.ElapsedMilliseconds}.");
                return (gpuSession, true, gpuEp);
            }
            catch (Exception ex)
            {
                _logger.Warn($"DirectML GPU initialization failed for BPM ({ex.Message}); falling back to CPU EP.");
            }
        }

        using var cpuOptions = CreateBaseOptions();
        cpuOptions.IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        cpuOptions.AppendExecutionProvider_CPU();
        var cpuSession = new InferenceSession(modelPath, cpuOptions);
        const string cpuEp = "CPU";
        _logger.Info(
            $"BPM ONNX session initialized: model={Path.GetFileName(modelPath)}, ep={cpuEp}, loadMs={sw.ElapsedMilliseconds}.");
        return (cpuSession, false, cpuEp);
    }

    private static SessionOptions CreateBaseOptions()
    {
        var options = new SessionOptions
        {
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            EnableMemoryPattern = false,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_WARNING
        };
        // 锁定静态时间维 frames=1500，确保 DirectML 仅编译一次 Compute Shader 且无显存碎片。
        options.AddFreeDimensionOverrideByName(DynamicFramesDimName, ChunkFrames);
        return options;
    }

    private static float[] Execute(InferenceSession session, float[] melBuffer)
    {
        var tensor = new DenseTensor<float>(melBuffer, [1, ChunkFrames, MelSpectrogramMath.NumMels]);
        var inputs = new[] { NamedOnnxValue.CreateFromTensor(InputTensorName, tensor) };
        using var outputs = session.Run(inputs);

        var beatValue = outputs.FirstOrDefault(o => string.Equals(o.Name, OutputBeatName, StringComparison.Ordinal))
            ?? outputs.First();
        var beatTensor = beatValue.AsTensor<float>();
        var result = new float[ChunkFrames];
        var span = beatTensor is DenseTensor<float> dense ? dense.Buffer.Span : default;
        if (!span.IsEmpty && span.Length >= ChunkFrames)
        {
            span[..ChunkFrames].CopyTo(result);
        }
        else
        {
            var count = Math.Min(ChunkFrames, (int)beatTensor.Length);
            for (var i = 0; i < count; i++)
            {
                result[i] = beatTensor.GetValue(i);
            }
        }

        return result;
    }

    private InferenceSession? DetachSessionLocked()
    {
        var slot = _sessionSlot;
        _sessionSlot = null;
        _loadedModelPath = null;
        _loadedWithGpu = false;
        return RetireSlotLocked(slot);
    }

    private static void DisposeSessionQuietly(InferenceSession? session)
    {
        if (session is null)
        {
            return;
        }

        try
        {
            session.Dispose();
        }
        catch
        {
            // Ignore dispose errors on native teardown.
        }
    }

    private void CancelIdleTimerLocked()
    {
        if (_idleTimer is not null)
        {
            try
            {
                _idleTimer.Dispose();
            }
            catch
            {
                // Ignore.
            }

            _idleTimer = null;
        }
    }
}
