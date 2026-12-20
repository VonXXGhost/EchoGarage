using System.Diagnostics;
using System.Text;
using System.Text.Json;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;

namespace EchoGarage.Infrastructure.Chords;

/// <summary>
/// 本地常驻 SheetSage2 Worker 子进程宿主（ADR-039 §5）：
/// <list type="bullet">
/// <item>严格懒启动：未分析时不启进程（0 MB RAM / 0 MB VRAM）；</item>
/// <item>单飞串行 JSON-Lines IPC，支持实时进度流与中途取消（取消时立即中止忙碌子进程停止 GPU 空转）；</item>
/// <item>分析完成后按 <see cref="ChordEngineSettings.IdleUnloadSeconds"/> 空闲自动退出（默认 60 秒），由 OS 100% 回收显存；</item>
/// <item>绑定 <see cref="JobObjectProcessGuard"/> 防止主进程异常崩溃留下孤儿进程。</item>
/// </list>
/// </summary>
public sealed class SheetSage2WorkerHost : IDisposable
{
    private readonly Func<(string PythonExe, string WorkerScript, string ModelDir)?> _endpointResolver;
    private readonly Func<int> _idleUnloadSecondsProvider;
    private readonly IAppLogger _logger;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly JobObjectProcessGuard _jobGuard = new();

    private Process? _process;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private Task? _stderrPump;
    private string _deviceDescription = "Tsumugi-Chords";
    private Timer? _idleTimer;
    private bool _disposed;

    public SheetSage2WorkerHost(
        Func<(string PythonExe, string WorkerScript, string ModelDir)?> endpointResolver,
        Func<int> idleUnloadSecondsProvider,
        IAppLogger logger)
    {
        _endpointResolver = endpointResolver ?? throw new ArgumentNullException(nameof(endpointResolver));
        _idleUnloadSecondsProvider = idleUnloadSecondsProvider ?? throw new ArgumentNullException(nameof(idleUnloadSecondsProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool IsRunning
    {
        get
        {
            lock (_stateGate)
            {
                return _process is { HasExited: false };
            }
        }
    }

    public Task<ChordAnalysisResult> AnalyzePcmFileAsync(
        string pcmFilePath,
        int sampleRate,
        IProgress<ChordAnalysisProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        AnalyzePcmFileAsync(pcmFilePath, sampleRate, channels: 1, progress, cancellationToken);

    public async Task<ChordAnalysisResult> AnalyzePcmFileAsync(
        string pcmFilePath,
        int sampleRate,
        int channels,
        IProgress<ChordAnalysisProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            CancelIdleTimer();
            progress?.Report(new ChordAnalysisProgress(0.06, "正在启动 Tsumugi-Chords 推理引擎…"));
            await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);

            var reqId = Guid.NewGuid().ToString("N");
            var requestJson = JsonSerializer.Serialize(new
            {
                cmd = "analyze",
                id = reqId,
                pcm_path = pcmFilePath,
                sample_rate = sampleRate,
                channels = Math.Max(1, channels)
            });

            StreamWriter stdin;
            StreamReader stdout;
            Process proc;
            lock (_stateGate)
            {
                if (_process is null || _process.HasExited || _stdin is null || _stdout is null)
                {
                    throw new ChordAnalysisException(pcmFilePath, "和弦推理子进程意外退出。");
                }

                proc = _process;
                stdin = _stdin;
                stdout = _stdout;
            }

            // 若推理期间被外部取消（例如用户切歌/切页），立即终止忙碌中的子进程释放 GPU，避免排队卡死。
            using var cancelReg = cancellationToken.Register(() =>
            {
                _logger.Debug($"Cancelling active chord worker request {reqId}; terminating worker process.");
                KillAndResetProcess(proc);
            });

            await stdin.WriteLineAsync(requestJson.AsMemory(), cancellationToken).ConfigureAwait(false);
            await stdin.FlushAsync(cancellationToken).ConfigureAwait(false);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? line;
                try
                {
                    line = await stdout.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    KillAndResetProcess(proc);
                    throw;
                }

                if (line is null)
                {
                    KillAndResetProcess(proc);
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new ChordAnalysisException(pcmFilePath, "和弦推理进程意外中断（可能是显存不足或环境损坏）。");
                }

                if (!line.TrimStart().StartsWith('{'))
                {
                    _logger.Debug($"[ChordWorker stdout] {line}");
                    continue;
                }

                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;

                if (string.Equals(type, "progress", StringComparison.Ordinal))
                {
                    var frac = root.TryGetProperty("fraction", out var f) ? f.GetDouble() : -1;
                    var stage = root.TryGetProperty("stage", out var s) ? (s.GetString() ?? "正在分析和弦…") : "正在分析和弦…";
                    progress?.Report(new ChordAnalysisProgress(frac, stage));
                    continue;
                }

                if (string.Equals(type, "error", StringComparison.Ordinal))
                {
                    var message = root.TryGetProperty("message", out var m) ? (m.GetString() ?? "推理失败") : "推理失败";
                    var trace = root.TryGetProperty("trace", out var tr) ? tr.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(trace))
                    {
                        _logger.Warn($"Chord worker returned error: {message}\n{trace}");
                    }

                    throw new ChordAnalysisException(pcmFilePath, $"和弦推理失败：{message}");
                }

                if (string.Equals(type, "result", StringComparison.Ordinal))
                {
                    var device = root.TryGetProperty("device", out var d)
                        ? (d.GetString() ?? _deviceDescription)
                        : _deviceDescription;
                    var chords = ParseChords(root);
                    var keys = ParseKeys(root);
                    var downbeats = ParseDownbeats(root);
                    var beatsMs = ParseBeats(root);
                    var sections = ParseSections(root);
                    stopwatch.Stop();

                    ScheduleIdleUnloadIfNeeded();
                    return new ChordAnalysisResult(
                        chords,
                        keys,
                        downbeats,
                        SheetSage2EngineManager.EngineId,
                        SheetSage2EngineManager.EngineVersion,
                        device,
                        stopwatch.Elapsed,
                        sections,
                        beatsMs);
                }
            }
        }
        finally
        {
            _runGate.Release();
        }
    }

    public async Task UnloadAsync(CancellationToken cancellationToken = default)
    {
        CancelIdleTimer();
        Process? proc;
        StreamWriter? stdin;
        lock (_stateGate)
        {
            proc = _process;
            stdin = _stdin;
            _process = null;
            _stdin = null;
            _stdout = null;
            _stderrPump = null;
        }

        if (proc is null)
        {
            return;
        }

        try
        {
            if (!proc.HasExited && stdin is not null)
            {
                try
                {
                    await stdin.WriteLineAsync("{\"cmd\":\"shutdown\",\"id\":\"bye\"}").ConfigureAwait(false);
                    await stdin.FlushAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Stdin already closed.
                }

                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                waitCts.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    await proc.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Fall through to hard kill.
                }
            }

            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore shutdown races.
        }
        finally
        {
            try
            {
                proc.Dispose();
            }
            catch
            {
                // Ignore dispose errors.
            }
        }

        _logger.Info("SheetSage2 chord worker unloaded; GPU/RAM released to OS.");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelIdleTimer();
        Process? proc;
        lock (_stateGate)
        {
            proc = _process;
            _process = null;
            _stdin = null;
            _stdout = null;
            _stderrPump = null;
        }

        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best effort.
            }
            finally
            {
                proc.Dispose();
            }
        }

        _jobGuard.Dispose();
        _runGate.Dispose();
    }

    private async Task EnsureStartedAsync(CancellationToken cancellationToken)
    {
        lock (_stateGate)
        {
            if (_process is { HasExited: false } && _stdin is not null && _stdout is not null)
            {
                return;
            }
        }

        var endpoint = _endpointResolver();
        if (endpoint is null)
        {
            throw new ChordAnalysisException(
                null,
                "尚未安装外置高精度和弦引擎（Tsumugi-Chords + SheetSage2-Refined），请前往「设置 → 播放与音频 → 和弦分析」一键安装。");
        }

        var (pythonExe, workerScript, modelDir) = endpoint.Value;
        var modelParentDir = Path.GetDirectoryName(modelDir) ?? Environment.CurrentDirectory;
        var hfRuntimeDir = Path.Combine(modelParentDir, ".hf-runtime");
        var numbaCacheDir = Path.Combine(modelParentDir, ".numba-cache");
        Directory.CreateDirectory(numbaCacheDir);
        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            WorkingDirectory = modelParentDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add(workerScript);
        psi.ArgumentList.Add("--mode");
        psi.ArgumentList.Add("serve");
        psi.ArgumentList.Add("--model-dir");
        psi.ArgumentList.Add(modelDir);
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["HF_HUB_OFFLINE"] = "1";
        psi.Environment["TRANSFORMERS_OFFLINE"] = "1";
        psi.Environment["HF_HOME"] = hfRuntimeDir;
        psi.Environment["HF_MODULES_CACHE"] = Path.Combine(hfRuntimeDir, "modules");
        psi.Environment["NUMBA_CACHE_DIR"] = numbaCacheDir;

        var proc = Process.Start(psi)
            ?? throw new ChordAnalysisException(null, $"无法启动和弦引擎进程：{pythonExe}");
        _jobGuard.TryAttach(proc);

        var stderrLog = new List<string>(8);
        var stderrPump = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var errLine = await proc.StandardError.ReadLineAsync().ConfigureAwait(false);
                    if (errLine is null)
                    {
                        break;
                    }

                    if (!string.IsNullOrWhiteSpace(errLine))
                    {
                        lock (stderrLog)
                        {
                            if (stderrLog.Count >= 8)
                            {
                                stderrLog.RemoveAt(0);
                            }

                            stderrLog.Add(errLine);
                        }

                        _logger.Debug($"[ChordWorker stderr] {errLine}");
                    }
                }
            }
            catch
            {
                // Ignore stream close on exit.
            }
        });

        using var readyCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readyCts.CancelAfter(TimeSpan.FromSeconds(45));

        try
        {
            while (true)
            {
                var line = await proc.StandardOutput.ReadLineAsync(readyCts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    string tail;
                    lock (stderrLog)
                    {
                        tail = string.Join(" | ", stderrLog.TakeLast(3));
                    }

                    throw new ChordAnalysisException(
                        null,
                        $"和弦引擎启动失败：{(string.IsNullOrWhiteSpace(tail) ? "进程提前退出" : tail)}");
                }

                if (!line.TrimStart().StartsWith('{'))
                {
                    _logger.Debug($"[ChordWorker init] {line}");
                    continue;
                }

                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.TryGetProperty("type", out var t) && t.GetString() == "ready")
                {
                    var device = root.TryGetProperty("device", out var d) ? (d.GetString() ?? "SheetSage2") : "SheetSage2";
                    lock (_stateGate)
                    {
                        _process = proc;
                        _stdin = proc.StandardInput;
                        _stdout = proc.StandardOutput;
                        _stderrPump = stderrPump;
                        _deviceDescription = device;
                    }

                    _logger.Info($"SheetSage2 chord worker ready: device={device}");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best effort.
            }

            proc.Dispose();
            throw new ChordAnalysisException(
                null,
                "和弦引擎启动超时（45 秒内未就绪），请尝试在设置页「验证引擎」确认环境正常。");
        }
        catch
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best effort.
            }

            proc.Dispose();
            throw;
        }
    }

    private void KillAndResetProcess(Process target)
    {
        var shouldDispose = false;
        lock (_stateGate)
        {
            if (ReferenceEquals(_process, target))
            {
                _process = null;
                _stdin = null;
                _stdout = null;
                _stderrPump = null;
                shouldDispose = true;
            }
        }

        try
        {
            if (!target.HasExited)
            {
                target.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore kill race.
        }

        if (shouldDispose)
        {
            try
            {
                target.Dispose();
            }
            catch
            {
                // Ignore dispose errors.
            }
        }
    }

    /// <summary>用户在设置页调整空闲释放策略后立即同步定时器（若当前空闲且改为立即释放则立即卸载；若改为程序关闭前保留则取消倒计时）。</summary>
    public void RefreshIdlePolicy()
    {
        if (!IsRunning || _disposed)
        {
            return;
        }

        // 若此刻正有分析任务占用锁则跳过；该任务结束时会按最新配置调用 ScheduleIdleUnloadIfNeeded。
        if (!_runGate.Wait(0))
        {
            return;
        }

        var unloadNow = false;
        try
        {
            if (IsRunning)
            {
                var idleSeconds = _idleUnloadSecondsProvider();
                if (idleSeconds < 0)
                {
                    CancelIdleTimer();
                }
                else if (idleSeconds == 0)
                {
                    CancelIdleTimer();
                    unloadNow = true;
                }
                else
                {
                    ArmIdleTimer(idleSeconds);
                }
            }
        }
        finally
        {
            _runGate.Release();
        }

        if (unloadNow)
        {
            _ = Task.Run(() => TryIdleUnloadAsync());
        }
    }

    private void ScheduleIdleUnloadIfNeeded()
    {
        var idleSeconds = _idleUnloadSecondsProvider();
        if (idleSeconds < 0)
        {
            // KeepUntilExit (-1)：程序关闭前始终保留推理子进程与显存。
            CancelIdleTimer();
            return;
        }

        if (idleSeconds == 0)
        {
            CancelIdleTimer();
            _ = Task.Run(() => UnloadAsync());
            return;
        }

        ArmIdleTimer(idleSeconds);
    }

    private void ArmIdleTimer(int idleSeconds)
    {
        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            _idleTimer?.Dispose();
            _idleTimer = new Timer(_ => _ = TryIdleUnloadAsync(), null, TimeSpan.FromSeconds(idleSeconds), Timeout.InfiniteTimeSpan);
        }
    }

    private async Task TryIdleUnloadAsync()
    {
        if (_disposed || _idleUnloadSecondsProvider() < 0)
        {
            return;
        }

        // 若此刻正好有新任务占用锁则跳过，由新任务结束时重新计时。
        if (!await _runGate.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            if (_idleUnloadSecondsProvider() < 0)
            {
                return;
            }

            await UnloadAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Debug($"Idle chord worker unload error: {ex.Message}");
        }
        finally
        {
            _runGate.Release();
        }
    }

    private void CancelIdleTimer()
    {
        lock (_stateGate)
        {
            _idleTimer?.Dispose();
            _idleTimer = null;
        }
    }

    private static IReadOnlyList<ChordEvent> ParseChords(JsonElement root)
    {
        if (!root.TryGetProperty("chords", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<ChordEvent>(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray())
        {
            if (item.TryGetProperty("s", out var s) &&
                item.TryGetProperty("e", out var e) &&
                item.TryGetProperty("c", out var c))
            {
                var start = s.GetInt64();
                var end = e.GetInt64();
                var symbol = c.GetString();
                if (end > start && !string.IsNullOrWhiteSpace(symbol))
                {
                    list.Add(new ChordEvent(start, end, symbol.Trim()));
                }
            }
        }

        return list;
    }

    private static IReadOnlyList<KeySegment> ParseKeys(JsonElement root)
    {
        if (!root.TryGetProperty("keys", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<KeySegment>(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray())
        {
            if (item.TryGetProperty("s", out var s) &&
                item.TryGetProperty("e", out var e) &&
                item.TryGetProperty("k", out var k))
            {
                var start = s.GetInt64();
                var end = e.GetInt64();
                var key = k.GetString();
                if (end > start && !string.IsNullOrWhiteSpace(key))
                {
                    list.Add(new KeySegment(start, end, key.Trim()));
                }
            }
        }

        return list;
    }

    private static IReadOnlyList<DownbeatMarker> ParseDownbeats(JsonElement root)
    {
        if (!root.TryGetProperty("downbeats", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<DownbeatMarker>(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray())
        {
            if (item.TryGetProperty("t", out var t))
            {
                var timeMs = t.GetInt64();
                var num = item.TryGetProperty("n", out var n) ? Math.Max(1, n.GetInt32()) : 4;
                var den = item.TryGetProperty("d", out var d) ? Math.Max(1, d.GetInt32()) : 4;
                if (timeMs >= 0)
                {
                    list.Add(new DownbeatMarker(timeMs, num, den));
                }
            }
        }

        return list;
    }

    private static IReadOnlyList<StructureSegment> ParseSections(JsonElement root)
    {
        if (!root.TryGetProperty("sections", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<StructureSegment>(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray())
        {
            if (item.TryGetProperty("s", out var s) &&
                item.TryGetProperty("e", out var e) &&
                item.TryGetProperty("l", out var l))
            {
                var start = s.GetInt64();
                var end = e.GetInt64();
                var label = l.GetString();
                if (end > start && !string.IsNullOrWhiteSpace(label))
                {
                    list.Add(new StructureSegment(start, end, label.Trim()));
                }
            }
        }

        return list;
    }

    private static IReadOnlyList<long> ParseBeats(JsonElement root)
    {
        if (!root.TryGetProperty("beats", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<long>(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var ms) && ms >= 0)
            {
                list.Add(ms);
            }
        }

        return list;
    }
}
