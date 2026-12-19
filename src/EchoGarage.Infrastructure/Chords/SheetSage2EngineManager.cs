using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Configuration;
using EchoGarage.Infrastructure.WebTags;

namespace EchoGarage.Infrastructure.Chords;

/// <summary>
/// 外置高精度和弦引擎（SheetSage2）一键隔离安装、国内镜像回退、硬件体检与卸载管理器（ADR-039 §2）。
/// 所有资产落盘在便携目录 <c>&lt;EchoGarageData&gt;\data\ChordEngine\</c>，绝不污染系统 PATH/注册表。
/// </summary>
public sealed partial class SheetSage2EngineManager : IChordEngineManager
{
    public const string EngineId = "sheetsage2-bf16";
    public const int EngineVersion = 1;
    public const string DisplayName = "SheetSage2 (MERT-v2 · BF16 高精度)";
    public const long MinimumFreeSpaceBytes = 8L * 1024 * 1024 * 1024; // 首次完整安装 8 GB 临时余量
    public const long MinimumResumeFreeSpaceBytes = 5L * 1024 * 1024 * 1024; // 跳过 .venv 重建直达步骤 4 时需 5 GB 余量

    private static readonly string[] CorePythonDependencies =
    [
        "transformers==4.45.2",
        "huggingface-hub==0.36.0",
        "safetensors==0.5.3",
        "numpy==1.24.3",
        "scipy==1.13.1",
        "mir_eval==0.8.2",
        "pretty_midi==0.2.10",
        "mido==1.3.3",
        "setuptools==78.1.1"
    ];

    private readonly AppPaths _paths;
    private readonly ChordWorkerLocator _workerLocator;
    private readonly Func<ChordEngineSettings> _chordSettingsProvider;
    private readonly Func<NetworkSettings> _networkSettingsProvider;
    private readonly WebTagHttpClientFactory _httpFactory;
    private readonly Func<CancellationToken, Task>? _beforeUninstallAsync;
    private readonly IAppLogger _logger;
    private readonly SemaphoreSlim _installGate = new(1, 1);

    private ChordGpuInfo? _cachedGpu;

    public SheetSage2EngineManager(
        AppPaths paths,
        ChordWorkerLocator workerLocator,
        Func<ChordEngineSettings> chordSettingsProvider,
        Func<NetworkSettings> networkSettingsProvider,
        WebTagHttpClientFactory httpFactory,
        IAppLogger logger,
        Func<CancellationToken, Task>? beforeUninstallAsync = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _workerLocator = workerLocator ?? throw new ArgumentNullException(nameof(workerLocator));
        _chordSettingsProvider = chordSettingsProvider ?? throw new ArgumentNullException(nameof(chordSettingsProvider));
        _networkSettingsProvider = networkSettingsProvider ?? throw new ArgumentNullException(nameof(networkSettingsProvider));
        _httpFactory = httpFactory ?? throw new ArgumentNullException(nameof(httpFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _beforeUninstallAsync = beforeUninstallAsync;
    }

    public string InstallDirectory => _paths.ChordEngineDirectory;
    public string UvExecutablePath => Path.Combine(InstallDirectory, "bin", "uv.exe");
    public string PythonInstallDirectory => Path.Combine(InstallDirectory, "python");
    public string VenvDirectory => Path.Combine(InstallDirectory, ".venv");
    public string VenvPythonExecutablePath => Path.Combine(VenvDirectory, "Scripts", "python.exe");
    public string ModelDirectory => Path.Combine(InstallDirectory, "model");
    public string ManifestPath => Path.Combine(ModelDirectory, "manifest.json");
    public string TempDirectory => Path.Combine(InstallDirectory, "tmp");

    public ChordGpuInfo ProbeHardware()
    {
        if (_cachedGpu is not null)
        {
            return _cachedGpu;
        }

        _cachedGpu = DetectNvidiaGpu();
        return _cachedGpu;
    }

    public ChordEngineStatus GetStatus()
    {
        var gpu = ProbeHardware();
        var workerScript = _workerLocator.ResolveWorkerScript();
        var hasWorker = !string.IsNullOrEmpty(workerScript);
        var hasPython = File.Exists(VenvPythonExecutablePath);
        var hasModel = File.Exists(ManifestPath) && File.Exists(Path.Combine(ModelDirectory, "config.json"));
        var installed = hasWorker && hasPython && hasModel;

        string? revision = null;
        if (hasModel)
        {
            revision = TryReadManifestSummary(ManifestPath);
        }

        var sizeBytes = Directory.Exists(InstallDirectory) ? ComputeDirectorySizeSafe(InstallDirectory) : 0L;
        var summary = installed
            ? $"已安装 · 占用约 {FormatBytes(sizeBytes)}" + (string.IsNullOrEmpty(revision) ? string.Empty : $" · {revision}")
            : hasPython || Directory.Exists(ModelDirectory)
                ? "安装未完成（可重新点击一键安装续传，或一键清理）"
                : "未安装（仅在使用「正在播放」页和弦可视化时需要）";

        return new ChordEngineStatus(
            EngineId,
            DisplayName,
            installed,
            hasWorker,
            InstallDirectory,
            hasPython ? VenvPythonExecutablePath : null,
            hasModel ? ModelDirectory : null,
            sizeBytes,
            revision,
            gpu,
            summary);
    }

    public async Task<ChordEngineStatus> InstallAsync(
        IProgress<ChordEngineInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!await _installGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            throw new ChordAnalysisException(null, "和弦引擎正在安装或卸载中，请稍候。");
        }

        try
        {
            var workerScript = _workerLocator.ResolveWorkerScript()
                ?? throw new ChordAnalysisException(
                    null,
                    $"程序目录缺少调度脚本 tools\\chord\\{ChordWorkerLocator.WorkerScriptFileName}，请检查发布文件完整性。");

            Directory.CreateDirectory(InstallDirectory);
            Directory.CreateDirectory(Path.Combine(InstallDirectory, "bin"));
            Directory.CreateDirectory(TempDirectory);

            var mirrors = ChordMirrorCatalog.Resolve(_chordSettingsProvider());
            var network = _networkSettingsProvider();
            var proxyOverrides = ChordMirrorCatalog.BuildProxyEnvironmentOverrides(network);
            var gpu = ProbeHardware();
            if (!gpu.HasNvidiaGpu)
            {
                _logger.Warn("Starting SheetSage2 install on a machine without detected NVIDIA CUDA GPU.");
            }

            _logger.Info(
                $"Starting SheetSage2 one-click install: preset={_chordSettingsProvider().MirrorPreset}, " +
                $"proxy={FormatProxyModeForLog(network)}, " +
                $"pypi={string.Join(",", mirrors.PypiIndexUrls)}, pytorch={mirrors.PytorchIndexUrl}, hf={mirrors.HuggingFaceEndpoint}");

            using var jobGuard = new JobObjectProcessGuard();

            // 断点续传检查：若 .venv 内的 Python / PyTorch CUDA 与全部依赖已完好，跳过步骤 1–3 直接续下模型。
            var (venvReady, venvSummary) = await ProbeExistingVenvAsync(
                workerScript,
                jobGuard,
                requireCudaBuild: gpu.HasNvidiaGpu,
                cancellationToken).ConfigureAwait(false);

            EnsureEnoughDiskSpace(
                InstallDirectory,
                venvReady ? MinimumResumeFreeSpaceBytes : MinimumFreeSpaceBytes);

            if (venvReady)
            {
                _logger.Info($"Reusing intact SheetSage2 Python environment ({venvSummary}); skipping steps 1-3.");
                progress?.Report(new ChordEngineInstallProgress(
                    3, 4, 0.70,
                    $"检测到现有 Python / PyTorch 环境完好（{venvSummary}），跳过重建直达步骤 4…",
                    $"断点续传：复用已有虚拟环境（{venvSummary}）"));
            }
            else
            {
                if (File.Exists(VenvPythonExecutablePath))
                {
                    _logger.Info($"Existing .venv probe failed ({venvSummary}); running full steps 1-3.");
                    progress?.Report(new ChordEngineInstallProgress(
                        1, 4, 0.01,
                        "检测到旧虚拟环境不完整，将执行完整依赖安装…",
                        $"环境检查未通过（{venvSummary}），开始完整安装步骤 1-3"));
                }

                // 第 1 步：从 PyPI 官版 wheel 提取 uv.exe（彻底绕开 GitHub Releases）
                progress?.Report(new ChordEngineInstallProgress(1, 4, 0.02, "步骤 1/4：准备独立包管理器 uv.exe…"));
                await EnsureUvInstalledAsync(mirrors, network, progress, cancellationToken).ConfigureAwait(false);

                // 第 2 步：安装独立便携 Python 3.11 并创建隔离虚拟环境
                progress?.Report(new ChordEngineInstallProgress(2, 4, 0.20, "步骤 2/4：安装隔离 Python 3.11 运行时…"));
                var uvEnv = BuildUvEnvironment(mirrors, proxyOverrides);
                await RunProcessCheckedAsync(
                    "uv python install 3.11",
                    UvExecutablePath,
                    ["python", "install", "3.11"],
                    InstallDirectory,
                    uvEnv,
                    jobGuard,
                    line => progress?.Report(new ChordEngineInstallProgress(2, 4, 0.26, "步骤 2/4：下载独立 Python 3.11…", line)),
                    cancellationToken).ConfigureAwait(false);

                progress?.Report(new ChordEngineInstallProgress(2, 4, 0.34, "步骤 2/4：创建隔离虚拟环境 (.venv)…"));
                await RunProcessCheckedAsync(
                    "uv venv --python 3.11",
                    UvExecutablePath,
                    ["venv", "--python", "3.11", "--clear", VenvDirectory],
                    InstallDirectory,
                    uvEnv,
                    jobGuard,
                    line => progress?.Report(new ChordEngineInstallProgress(2, 4, 0.36, "步骤 2/4：创建隔离虚拟环境…", line)),
                    cancellationToken).ConfigureAwait(false);

                // 第 3 步：安装 PyTorch CUDA 12.6 + Transformers 与乐理依赖（支持主/备镜像回退）
                progress?.Report(new ChordEngineInstallProgress(3, 4, 0.40, "步骤 3/4：安装 PyTorch CUDA 12.6（约 2.6 GB，无需手动装 CUDA）…"));
                await InstallPytorchAndDepsAsync(mirrors, uvEnv, jobGuard, progress, cancellationToken).ConfigureAwait(false);
            }

            // 第 4 步：拉取 SheetSage2 + MERT-v2-FullSong 并合并为纯 BF16 离线模型
            progress?.Report(new ChordEngineInstallProgress(4, 4, 0.72, "步骤 4/4：下载 SheetSage2 与 MERT-v2 权重并合并为 BF16 离线模型…"));
            var hfCacheDir = Path.Combine(TempDirectory, "hf-cache");
            Directory.CreateDirectory(hfCacheDir);
            var mergeEnv = new Dictionary<string, string?>(proxyOverrides, StringComparer.OrdinalIgnoreCase)
            {
                ["HF_ENDPOINT"] = mirrors.HuggingFaceEndpoint,
                ["HF_HOME"] = hfCacheDir,
                ["HF_HUB_DISABLE_TELEMETRY"] = "1",
                ["HF_HUB_DISABLE_SYMLINKS_WARNING"] = "1",
                ["PYTHONUTF8"] = "1"
            };

            await RunProcessCheckedAsync(
                $"sheetsage2_worker --mode merge-bf16 (HF_ENDPOINT={mirrors.HuggingFaceEndpoint})",
                VenvPythonExecutablePath,
                ["-u", workerScript, "--mode", "merge-bf16", "--output-dir", ModelDirectory],
                InstallDirectory,
                mergeEnv,
                jobGuard,
                line =>
                {
                    if (TryParseWorkerProgressLine(line, out var subFrac, out var subStage))
                    {
                        var mapped = 0.72 + Math.Clamp(subFrac, 0, 1) * 0.25;
                        progress?.Report(new ChordEngineInstallProgress(4, 4, mapped, $"步骤 4/4：{subStage}", subStage));
                    }
                    else if (TryExtractWorkerErrorSummary(line, out var errSummary))
                    {
                        progress?.Report(new ChordEngineInstallProgress(4, 4, 0.80, "步骤 4/4：下载或合并模型出错", $"[错误原因] {errSummary}"));
                    }
                    else if (!string.IsNullOrWhiteSpace(line))
                    {
                        progress?.Report(new ChordEngineInstallProgress(4, 4, 0.80, "步骤 4/4：下载与合并 BF16 模型…", line));
                    }
                },
                cancellationToken).ConfigureAwait(false);

            // 清理临时缓存释放 ~3–4 GB 磁盘空间
            progress?.Report(new ChordEngineInstallProgress(4, 4, 0.98, "正在清理安装临时缓存…"));
            TryDeleteDirectoryRecursive(TempDirectory);

            var status = GetStatus();
            if (!status.IsInstalled)
            {
                throw new ChordAnalysisException(null, "安装流程结束但未检测到完整的模型清单文件，请检查日志重试。");
            }

            progress?.Report(new ChordEngineInstallProgress(4, 4, 1.0, "SheetSage2 高精度引擎安装完成！"));
            _logger.Info($"SheetSage2 install succeeded: {status.SummaryText}");
            return status;
        }
        catch (OperationCanceledException)
        {
            _logger.Info("SheetSage2 one-click install cancelled by user.");
            throw;
        }
        catch (ChordAnalysisException ex)
        {
            _logger.Error($"SheetSage2 one-click install failed: {ex.FriendlyMessage}", ex.InnerException);
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error("SheetSage2 one-click install failed unexpectedly", ex);
            throw;
        }
        finally
        {
            _installGate.Release();
        }
    }

    public async Task<(bool Success, string Message)> VerifyAsync(CancellationToken cancellationToken = default)
    {
        var status = GetStatus();
        if (!status.IsInstalled || status.PythonExecutablePath is null || status.ModelDirectory is null)
        {
            return (false, "外置和弦引擎尚未安装完整。");
        }

        var workerScript = _workerLocator.ResolveWorkerScript();
        if (string.IsNullOrEmpty(workerScript))
        {
            return (false, $"缺少调度脚本 tools\\chord\\{ChordWorkerLocator.WorkerScriptFileName}。");
        }

        using var jobGuard = new JobObjectProcessGuard();
        var stdoutLines = new List<string>();
        var stderrLines = new List<string>();
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["PYTHONUTF8"] = "1"
        };

        var exitCode = await RunProcessAsync(
            status.PythonExecutablePath,
            ["-u", workerScript, "--mode", "verify", "--model-dir", status.ModelDirectory],
            InstallDirectory,
            env,
            jobGuard,
            line => stdoutLines.Add(line),
            line => stderrLines.Add(line),
            cancellationToken).ConfigureAwait(false);

        var lastJson = stdoutLines.LastOrDefault(l => l.TrimStart().StartsWith('{'));
        if (!string.IsNullOrEmpty(lastJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(lastJson);
                var root = doc.RootElement;
                var ok = root.TryGetProperty("ok", out var okProp) && okProp.GetBoolean();
                if (ok)
                {
                    var cuda = root.TryGetProperty("cuda", out var c) && c.GetBoolean();
                    var device = root.TryGetProperty("device", out var d) ? d.GetString() : "未知设备";
                    var vram = root.TryGetProperty("vram_mb", out var v) ? v.GetInt32() : 0;
                    var torchVer = root.TryGetProperty("torch_version", out var t) ? t.GetString() : string.Empty;
                    var gpuText = cuda ? $"CUDA 就绪（{device} · {vram} MB VRAM）" : "未检测到 CUDA，将回退 CPU（较慢）";
                    return (true, $"验证通过 · PyTorch {torchVer} · {gpuText}");
                }

                var err = root.TryGetProperty("error", out var e) ? e.GetString() : "未知错误";
                return (false, $"验证失败：{err}");
            }
            catch
            {
                // Fall through to exit-code diagnostic.
            }
        }

        var tail = stderrLines.Count > 0 ? stderrLines[^1] : $"退出码 {exitCode}";
        return (false, $"引擎验证失败：{tail}");
    }

    public async Task UninstallAsync(CancellationToken cancellationToken = default)
    {
        await _installGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_beforeUninstallAsync is not null)
            {
                await _beforeUninstallAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!Directory.Exists(InstallDirectory))
            {
                return;
            }

            for (var attempt = 0; attempt < 4; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    Directory.Delete(InstallDirectory, recursive: true);
                    _logger.Info($"Uninstalled external chord engine directory: {InstallDirectory}");
                    return;
                }
                catch (Exception ex) when (attempt < 3 && (ex is IOException or UnauthorizedAccessException))
                {
                    await Task.Delay(250 * (attempt + 1), cancellationToken).ConfigureAwait(false);
                }
            }

            throw new ChordAnalysisException(
                null,
                $"未能完全删除引擎目录（部分文件可能仍被占用），可稍后重试或手动删除：{InstallDirectory}");
        }
        finally
        {
            _installGate.Release();
        }
    }

    private async Task EnsureUvInstalledAsync(
        ResolvedChordMirrors mirrors,
        NetworkSettings network,
        IProgress<ChordEngineInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (File.Exists(UvExecutablePath) && IsValidPeExecutable(UvExecutablePath))
        {
            progress?.Report(new ChordEngineInstallProgress(1, 4, 0.16, "步骤 1/4：已检测到就绪的 uv.exe"));
            return;
        }

        Exception? lastError = null;
        foreach (var pypiBase in mirrors.PypiIndexUrls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var simpleUrl = pypiBase.TrimEnd('/') + "/uv/";
            try
            {
                progress?.Report(new ChordEngineInstallProgress(1, 4, 0.04, $"步骤 1/4：从 {new Uri(simpleUrl).Host} 获取 uv 索引…", $"GET {simpleUrl}"));
                using var client = CreateLongDownloadClient(network);
                var html = await client.GetStringAsync(simpleUrl, cancellationToken).ConfigureAwait(false);
                var wheelUrl = FindLatestUvWinAmd64WheelUrl(html, new Uri(simpleUrl));
                if (string.IsNullOrEmpty(wheelUrl))
                {
                    throw new InvalidOperationException($"索引页中未找到 win_amd64 平台的 uv wheel：{simpleUrl}");
                }

                var tempWheel = Path.Combine(TempDirectory, $"uv-{Guid.NewGuid():N}.whl");
                try
                {
                    progress?.Report(new ChordEngineInstallProgress(1, 4, 0.07, "步骤 1/4：正在下载 uv 包…", $"下载 {wheelUrl}"));
                    await DownloadFileAsync(
                        client,
                        wheelUrl,
                        tempWheel,
                        frac => progress?.Report(new ChordEngineInstallProgress(1, 4, 0.07 + frac * 0.09, $"步骤 1/4：正在下载 uv（{frac * 100:0}%）…")),
                        cancellationToken).ConfigureAwait(false);

                    if (!ExtractUvExeFromWheel(tempWheel, UvExecutablePath))
                    {
                        throw new InvalidDataException("已下载的 uv wheel 中未找到 uv.exe。");
                    }

                    progress?.Report(new ChordEngineInstallProgress(1, 4, 0.18, "步骤 1/4：uv.exe 提取完成"));
                    return;
                }
                finally
                {
                    TryDeleteFile(tempWheel);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex;
                _logger.Warn($"Failed to bootstrap uv from {simpleUrl}: {ex.Message}");
            }
        }

        throw new ChordAnalysisException(
            null,
            $"下载独立包管理器 uv 失败：{lastError?.Message ?? "请检查网络、镜像或代理设置。"}",
            lastError);
    }

    private async Task InstallPytorchAndDepsAsync(
        ResolvedChordMirrors mirrors,
        Dictionary<string, string?> uvEnv,
        JobObjectProcessGuard jobGuard,
        IProgress<ChordEngineInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var primaryPypi = mirrors.PypiIndexUrls[0];

        // 1) 安装 PyTorch + TorchAudio CUDA 12.6（主镜像失败则回退到阿里云 find-links）
        try
        {
            await RunProcessCheckedAsync(
                $"uv pip install torch+cu126 ({mirrors.PytorchIndexUrl})",
                UvExecutablePath,
                [
                    "pip", "install",
                    "--python", VenvPythonExecutablePath,
                    "--index-url", mirrors.PytorchIndexUrl,
                    "--extra-index-url", primaryPypi,
                    "--index-strategy", "unsafe-best-match",
                    "torch==2.8.0+cu126",
                    "torchaudio==2.8.0+cu126"
                ],
                InstallDirectory,
                uvEnv,
                jobGuard,
                line => progress?.Report(new ChordEngineInstallProgress(3, 4, 0.50, "步骤 3/4：安装 PyTorch CUDA 12.6…", line)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !string.IsNullOrEmpty(mirrors.PytorchFallbackFindLinksUrl))
        {
            _logger.Warn($"Primary PyTorch mirror ({mirrors.PytorchIndexUrl}) failed: {ex.Message}. Falling back to {mirrors.PytorchFallbackFindLinksUrl}");
            progress?.Report(new ChordEngineInstallProgress(3, 4, 0.48, "步骤 3/4：主 PyTorch 镜像失败，自动切换备用镜像重试…", ex.Message));

            await RunProcessCheckedAsync(
                $"uv pip install torch+cu126 fallback ({mirrors.PytorchFallbackFindLinksUrl})",
                UvExecutablePath,
                [
                    "pip", "install",
                    "--python", VenvPythonExecutablePath,
                    "--find-links", mirrors.PytorchFallbackFindLinksUrl!,
                    "--default-index", primaryPypi,
                    "torch==2.8.0+cu126",
                    "torchaudio==2.8.0+cu126"
                ],
                InstallDirectory,
                uvEnv,
                jobGuard,
                line => progress?.Report(new ChordEngineInstallProgress(3, 4, 0.54, "步骤 3/4：通过备用镜像安装 PyTorch CUDA…", line)),
                cancellationToken).ConfigureAwait(false);
        }

        // 2) 安装其余纯 Python / 科学计算依赖（主/备 PyPI 回退）
        progress?.Report(new ChordEngineInstallProgress(3, 4, 0.62, "步骤 3/4：安装 Transformers 与音频依赖…"));
        Exception? lastDepError = null;
        foreach (var pypi in mirrors.PypiIndexUrls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var args = new List<string>
                {
                    "pip", "install",
                    "--python", VenvPythonExecutablePath,
                    "--default-index", pypi
                };
                args.AddRange(CorePythonDependencies);

                await RunProcessCheckedAsync(
                    $"uv pip install deps ({pypi})",
                    UvExecutablePath,
                    args,
                    InstallDirectory,
                    uvEnv,
                    jobGuard,
                    line => progress?.Report(new ChordEngineInstallProgress(3, 4, 0.67, "步骤 3/4：安装依赖包…", line)),
                    cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastDepError = ex;
                _logger.Warn($"Installing Python deps from {pypi} failed: {ex.Message}");
            }
        }

        throw new ChordAnalysisException(
            null,
            $"安装 Python 依赖包失败：{lastDepError?.Message ?? "请检查网络或镜像设置。"}",
            lastDepError);
    }

    private Dictionary<string, string?> BuildUvEnvironment(
        ResolvedChordMirrors mirrors,
        IReadOnlyDictionary<string, string?> proxyOverrides)
    {
        var env = new Dictionary<string, string?>(proxyOverrides, StringComparer.OrdinalIgnoreCase)
        {
            ["UV_PYTHON_INSTALL_DIR"] = PythonInstallDirectory,
            ["UV_CACHE_DIR"] = Path.Combine(TempDirectory, "uv-cache"),
            ["UV_NO_CONFIG"] = "1",
            ["PYTHONUTF8"] = "1"
        };

        if (!string.IsNullOrEmpty(mirrors.PythonInstallMirrorUrl))
        {
            env["UV_PYTHON_INSTALL_MIRROR"] = mirrors.PythonInstallMirrorUrl;
        }

        return env;
    }

    private HttpClient CreateLongDownloadClient(NetworkSettings network)
    {
        var handler = _httpFactory.CreateHandler(network);
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "EchoGarage/1.1.0");
        return client;
    }

    private static async Task DownloadFileAsync(
        HttpClient client,
        string url,
        string targetPath,
        Action<double> onFraction,
        CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long downloaded = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            downloaded += read;
            if (total is > 0)
            {
                onFraction(Math.Clamp((double)downloaded / total.Value, 0.0, 1.0));
            }
        }
    }

    /// <summary>从 PEP 503 simple HTML 页面中解析最新版本的 <c>uv-*-py3-none-win_amd64.whl</c> 绝对下载链接。</summary>
    internal static string? FindLatestUvWinAmd64WheelUrl(string simplePageHtml, Uri baseUri)
    {
        if (string.IsNullOrWhiteSpace(simplePageHtml))
        {
            return null;
        }

        var bestVersion = (Major: -1, Minor: -1, Patch: -1);
        string? bestUrl = null;
        foreach (Match match in UvWheelHrefRegex().Matches(simplePageHtml))
        {
            var rawHref = WebUtility.HtmlDecode(match.Groups["href"].Value);
            var hashIdx = rawHref.IndexOf('#');
            if (hashIdx >= 0)
            {
                rawHref = rawHref[..hashIdx];
            }

            if (!int.TryParse(match.Groups["maj"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maj) ||
                !int.TryParse(match.Groups["min"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var min) ||
                !int.TryParse(match.Groups["pat"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pat))
            {
                continue;
            }

            if (Uri.TryCreate(baseUri, rawHref, out var resolved) &&
                CompareSemVer((maj, min, pat), bestVersion) >= 0)
            {
                bestVersion = (maj, min, pat);
                bestUrl = resolved.AbsoluteUri;
            }
        }

        return bestUrl;
    }

    private static int CompareSemVer((int Major, int Minor, int Patch) a, (int Major, int Minor, int Patch) b)
    {
        if (a.Major != b.Major) return a.Major.CompareTo(b.Major);
        if (a.Minor != b.Minor) return a.Minor.CompareTo(b.Minor);
        return a.Patch.CompareTo(b.Patch);
    }

    /// <summary>从官方 <c>uv-*.whl</c> ZIP 包中提取 <c>uv.exe</c> 并原子写入目标路径。</summary>
    internal static bool ExtractUvExeFromWheel(string wheelPath, string targetExePath)
    {
        using var archive = ZipFile.OpenRead(wheelPath);
        var entry = archive.Entries.FirstOrDefault(e =>
            e.FullName.EndsWith("/scripts/uv.exe", StringComparison.OrdinalIgnoreCase) ||
            e.FullName.Equals("uv.exe", StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            return false;
        }

        var parent = Path.GetDirectoryName(targetExePath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var tempPath = targetExePath + $".tmp.{Guid.NewGuid():N}";
        try
        {
            entry.ExtractToFile(tempPath, overwrite: true);
            if (!IsValidPeExecutable(tempPath))
            {
                return false;
            }

            File.Move(tempPath, targetExePath, overwrite: true);
            return true;
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static bool IsValidPeExecutable(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 64)
            {
                return false;
            }

            return fs.ReadByte() == 'M' && fs.ReadByte() == 'Z';
        }
        catch
        {
            return false;
        }
    }

    private async Task<(bool Ready, string Summary)> ProbeExistingVenvAsync(
        string workerScript,
        JobObjectProcessGuard jobGuard,
        bool requireCudaBuild,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(VenvPythonExecutablePath))
        {
            return (false, "虚拟环境尚未创建");
        }

        try
        {
            var stdoutLines = new List<string>();
            var stderrLines = new List<string>();
            var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["PYTHONUTF8"] = "1"
            };

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

            var exitCode = await RunProcessAsync(
                VenvPythonExecutablePath,
                ["-u", workerScript, "--mode", "check-env"],
                InstallDirectory,
                env,
                jobGuard,
                line => stdoutLines.Add(line),
                line => stderrLines.Add(line),
                timeoutCts.Token).ConfigureAwait(false);

            var lastJson = stdoutLines.LastOrDefault(l => l.TrimStart().StartsWith('{'));
            if (!string.IsNullOrEmpty(lastJson))
            {
                var ok = TryParseVenvCheckOutput(lastJson, requireCudaBuild, out var summary);
                if (exitCode == 0 && ok)
                {
                    return (true, summary);
                }

                return (false, string.IsNullOrWhiteSpace(summary) ? $"exit={exitCode}" : summary);
            }

            var detail = stderrLines.Count > 0 ? stderrLines[^1] : $"exit={exitCode}";
            return (false, detail);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    internal static bool TryParseVenvCheckOutput(string jsonLine, bool requireCudaBuild, out string summary)
    {
        summary = string.Empty;
        if (string.IsNullOrWhiteSpace(jsonLine))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            var ready = root.TryGetProperty("ready", out var readyProp) && readyProp.GetBoolean();
            var torchVer = root.TryGetProperty("torch", out var torchProp) ? torchProp.GetString() ?? string.Empty : string.Empty;
            var tfVer = root.TryGetProperty("transformers", out var tfProp) ? tfProp.GetString() ?? string.Empty : string.Empty;
            var cudaBuild = root.TryGetProperty("cuda_build", out var cbProp) && cbProp.GetBoolean();

            if (!ready)
            {
                var missing = root.TryGetProperty("missing", out var mProp) ? mProp.GetString() : null;
                var error = root.TryGetProperty("error", out var eProp) ? eProp.GetString() : null;
                summary = !string.IsNullOrEmpty(missing)
                    ? $"缺少模块 {missing}"
                    : (!string.IsNullOrEmpty(error) ? error : "依赖不完整");
                return false;
            }

            if (requireCudaBuild && !cudaBuild)
            {
                summary = $"当前 PyTorch ({torchVer}) 非 CUDA 构建，需要重装";
                return false;
            }

            summary = $"PyTorch {torchVer} · Transformers {tfVer}";
            return true;
        }
        catch
        {
            summary = "环境自检输出解析失败";
            return false;
        }
    }

    internal static bool TryExtractWorkerErrorSummary(string line, out string summary)
    {
        summary = string.Empty;
        if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{'))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp) || typeProp.GetString() != "error")
            {
                return false;
            }

            var chain = root.TryGetProperty("cause_chain", out var chainProp) ? chainProp.GetString() : null;
            var msg = root.TryGetProperty("message", out var msgProp) ? msgProp.GetString() : null;
            var endpoint = root.TryGetProperty("endpoint", out var epProp) ? epProp.GetString() : null;
            var proxyFlag = root.TryGetProperty("proxy_configured", out var pxProp) && pxProp.ValueKind == JsonValueKind.True;

            var detail = !string.IsNullOrWhiteSpace(chain) ? chain : (msg ?? string.Empty);
            if (string.IsNullOrWhiteSpace(detail))
            {
                return false;
            }

            var prefix = string.IsNullOrWhiteSpace(endpoint)
                ? string.Empty
                : $"[{endpoint}{(proxyFlag ? " · 已启用代理" : " · 直连")}] ";
            summary = prefix + detail;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static string FormatProxyModeForLog(NetworkSettings? network)
    {
        var normalized = NetworkSettings.Normalize(network);
        return normalized.ProxyMode switch
        {
            WebProxyMode.Direct => "Direct",
            WebProxyMode.Custom => NetworkSettings.TryNormalizeProxyUrl(normalized.CustomProxyUrl, out var url)
                ? RedactProxyCredentials(url)
                : "Custom(invalid)",
            _ => "System"
        };
    }

    private static string RedactProxyCredentials(string proxyUrl)
    {
        if (Uri.TryCreate(proxyUrl, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.UserInfo))
        {
            return $"{uri.Scheme}://***@{uri.Authority}";
        }

        return proxyUrl;
    }

    private static void EnsureEnoughDiskSpace(string path, long requiredBytes)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root))
            {
                return;
            }

            var drive = new DriveInfo(root);
            if (drive.IsReady && drive.AvailableFreeSpace < requiredBytes)
            {
                var availGb = drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                var reqGb = requiredBytes / (1024.0 * 1024.0 * 1024.0);
                throw new ChordAnalysisException(
                    null,
                    $"目标磁盘 {root} 可用空间不足（当前仅剩 {availGb:0.1} GB，本阶段需至少 {reqGb:0.1} GB 临时空间，安装后约占 4.5 GB）。");
            }
        }
        catch (ChordAnalysisException)
        {
            throw;
        }
        catch
        {
            // Non-local or UNC path without DriveInfo; proceed.
        }
    }

    private async Task RunProcessCheckedAsync(
        string stepLabel,
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environmentOverrides,
        JobObjectProcessGuard jobGuard,
        Action<string> onLine,
        CancellationToken cancellationToken)
    {
        var tail = new Queue<string>(32);
        string? structuredError = null;
        var exitCode = await RunProcessAsync(
            fileName,
            arguments,
            workingDirectory,
            environmentOverrides,
            jobGuard,
            line =>
            {
                RecordTail(tail, line);
                if (TryExtractWorkerErrorSummary(line, out var err))
                {
                    structuredError = err;
                }

                onLine(line);
            },
            line =>
            {
                RecordTail(tail, line);
                onLine(line);
            },
            cancellationToken).ConfigureAwait(false);

        if (exitCode != 0)
        {
            string[] tailSnapshot;
            lock (tail)
            {
                tailSnapshot = tail.ToArray();
            }

            _logger.Error(
                $"Chord engine install command failed [{stepLabel}] (exit={exitCode}, exe={Path.GetFileName(fileName)}):\n" +
                string.Join("\n", tailSnapshot));

            var summary = !string.IsNullOrWhiteSpace(structuredError)
                ? structuredError
                : string.Join(" | ", tailSnapshot.TakeLast(4));
            throw new ChordAnalysisException(
                null,
                $"安装命令执行失败（退出码 {exitCode}）：{(string.IsNullOrWhiteSpace(summary) ? Path.GetFileName(fileName) : summary)}");
        }
    }

    private static async Task<int> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environmentOverrides,
        JobObjectProcessGuard jobGuard,
        Action<string> onStdout,
        Action<string> onStderr,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        foreach (var (key, val) in environmentOverrides)
        {
            if (val is null)
            {
                psi.Environment.Remove(key);
            }
            else
            {
                psi.Environment[key] = val;
            }
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动外部进程：{fileName}");
        jobGuard.TryAttach(process);

        using var cancelReg = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore kill race.
            }
        });

        var stdoutTask = PumpStreamAsync(process.StandardOutput, onStdout, cancellationToken);
        var stderrTask = PumpStreamAsync(process.StandardError, onStderr, cancellationToken);

        await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync(cancellationToken)).ConfigureAwait(false);
        return process.ExitCode;
    }

    private static async Task PumpStreamAsync(StreamReader reader, Action<string> onLine, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (!string.IsNullOrWhiteSpace(line))
            {
                onLine(line);
            }
        }
    }

    private static void RecordTail(Queue<string> tail, string line)
    {
        lock (tail)
        {
            if (tail.Count >= 32)
            {
                tail.Dequeue();
            }

            tail.Enqueue(line.Trim());
        }
    }

    private static bool TryParseWorkerProgressLine(string line, out double fraction, out string stage)
    {
        fraction = 0;
        stage = string.Empty;
        if (!line.TrimStart().StartsWith('{'))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp) || typeProp.GetString() != "progress")
            {
                return false;
            }

            fraction = root.TryGetProperty("fraction", out var fracProp) ? fracProp.GetDouble() : 0;
            stage = root.TryGetProperty("stage", out var stageProp) ? (stageProp.GetString() ?? string.Empty) : string.Empty;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static ChordGpuInfo DetectNvidiaGpu()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "--query-gpu=name,memory.total,driver_version --format=csv,noheader,nounits",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc is not null && proc.WaitForExit(2500) && proc.ExitCode == 0)
            {
                var line = proc.StandardOutput.ReadLine();
                if (!string.IsNullOrWhiteSpace(line))
                {
                    var parts = line.Split(',');
                    var name = parts[0].Trim();
                    long? vramMb = parts.Length > 1 && long.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb)
                        ? mb
                        : null;
                    var driver = parts.Length > 2 ? parts[2].Trim() : null;
                    return new ChordGpuInfo(true, name, vramMb, driver);
                }
            }
        }
        catch
        {
            // nvidia-smi not installed -> likely no NVIDIA driver/GPU.
        }

        return new ChordGpuInfo(false, "未检测到 NVIDIA CUDA 独显", null);
    }

    private static string? TryReadManifestSummary(string manifestPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
            var root = doc.RootElement;
            var dtype = root.TryGetProperty("dtype", out var d) ? d.GetString() : null;
            var torch = root.TryGetProperty("torch_version", out var t) ? t.GetString() : null;
            return string.IsNullOrEmpty(torch) ? dtype : $"{dtype} · PyTorch {torch}";
        }
        catch
        {
            return null;
        }
    }

    private static long ComputeDirectorySizeSafe(string dirPath)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch
                {
                    // Skip transient or unreadable files.
                }
            }
        }
        catch
        {
            // Best effort.
        }

        return total;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
        {
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.2} GB";
        }

        if (bytes >= 1024L * 1024)
        {
            return $"{bytes / (1024.0 * 1024.0):0.0} MB";
        }

        return $"{bytes / 1024.0:0.0} KB";
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best effort.
        }
    }

    private static void TryDeleteDirectoryRecursive(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best effort.
        }
    }

    [GeneratedRegex(
        "href\\s*=\\s*\"(?<href>[^\"]*uv-(?<maj>\\d+)\\.(?<min>\\d+)\\.(?<pat>\\d+)-py3-none-win_amd64\\.whl[^\"]*)\"",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UvWheelHrefRegex();
}
