using System.Text.Json.Serialization;

namespace EchoGarage.Core.Models;

/// <summary>「正在播放」页底部可视化卡片的独立形态（ADR-039）。</summary>
public enum NowPlayingVisualizerKind
{
    /// <summary>跟随全局播放可视化设置（与播放列表右栏保持一致，默认）。</summary>
    FollowGlobal = 0,

    /// <summary>分段频谱图（Spectrum Analyzer）。</summary>
    Spectrum = 1,

    /// <summary>和弦进行可视化（经典音名 + 关系大调罗马数字双显，仅限正在播放页）。</summary>
    Chords = 2,

    /// <summary>关闭「正在播放」页底部可视化卡片。</summary>
    None = 3
}

/// <summary>和弦罗马数字级数的大小写风格（ADR-039 §6.2）。</summary>
public enum ChordRomanStyle
{
    /// <summary>日系 / ChordTube 风格：罗马数字统一大写 + 品质后缀（如 IIm7、VIm7、#IVm7♭5）。</summary>
    JapaneseUppercase = 0,

    /// <summary>欧美学院风格：小三/减/半减用小写（如 ii7、vi7、#ivø7）。</summary>
    WesternCase = 1
}

/// <summary>和弦双行显示中主行（大字）优先展示的内容。</summary>
public enum ChordPrimaryLine
{
    /// <summary>经典音名为主行，罗马数字为次行（默认）。</summary>
    ClassicFirst = 0,

    /// <summary>罗马数字为主行，经典音名为次行。</summary>
    RomanFirst = 1
}

/// <summary>和弦可视化的排版布局模式。</summary>
public enum ChordLayoutMode
{
    /// <summary>多行小节网格（默认，参考 ChordTube：按曲式段落严格首小节左对齐，每行最多 4 小节）。</summary>
    MeasureGrid = 0,

    /// <summary>单行横向滚动时间轴（左侧当前和弦焦点卡 + 右侧连续滚动）。</summary>
    Timeline = 1
}

/// <summary>外置和弦引擎一键安装的下载镜像预设（ADR-039 §2.2）。</summary>
public enum ChordMirrorPreset
{
    /// <summary>国内镜像源（清华 PyPI / npmmirror / 南大与阿里云 PyTorch / hf-mirror，默认推荐）。</summary>
    ChinaMirror = 0,

    /// <summary>官方直连源（PyPI / GitHub python-build-standalone / PyTorch / HuggingFace）。</summary>
    Official = 1,

    /// <summary>用户自定义镜像 URL。</summary>
    Custom = 2
}

/// <summary>单个和弦事件（按时间顺序排列）。</summary>
public sealed record ChordEvent(
    [property: JsonPropertyName("s")] long StartMs,
    [property: JsonPropertyName("e")] long EndMs,
    [property: JsonPropertyName("c")] string Symbol);

/// <summary>局部调性区间（支持全曲多次转调，如 "E:major"、"C#:minor"）。</summary>
public sealed record KeySegment(
    [property: JsonPropertyName("s")] long StartMs,
    [property: JsonPropertyName("e")] long EndMs,
    [property: JsonPropertyName("k")] string Key);

/// <summary>强拍与拍号标记（用于在时间轴与小节网格上划分真实小节）。</summary>
public sealed record DownbeatMarker(
    [property: JsonPropertyName("t")] long TimeMs,
    [property: JsonPropertyName("n")] int Numerator = 4,
    [property: JsonPropertyName("d")] int Denominator = 4);

/// <summary>曲式段落区间（由 SheetSage2 <c>structure</c> 任务识别，如 intro / verse / pre-chorus / chorus / bridge / outro）。</summary>
public sealed record StructureSegment(
    [property: JsonPropertyName("s")] long StartMs,
    [property: JsonPropertyName("e")] long EndMs,
    [property: JsonPropertyName("l")] string Label);

/// <summary>单次和弦分析的完整结果。</summary>
public sealed record ChordAnalysisResult(
    IReadOnlyList<ChordEvent> Chords,
    IReadOnlyList<KeySegment> KeySegments,
    IReadOnlyList<DownbeatMarker> Downbeats,
    string EngineId,
    int EngineVersion,
    string DeviceDescription,
    TimeSpan Elapsed,
    IReadOnlyList<StructureSegment>? Sections = null,
    IReadOnlyList<long>? BeatsMs = null);

/// <summary>和弦后台分析阶段与进度（0..1，未知时为 -1）。</summary>
public sealed record ChordAnalysisProgress(double Fraction, string Stage);

/// <summary>SQLite <c>track_chord_cache</c> 表持久化记录（schema v10）。</summary>
public sealed class ChordCacheEntry
{
    public string Path { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public DateTime ModifiedAtUtc { get; set; }
    public long DurationMs { get; set; }
    public string EngineId { get; set; } = string.Empty;
    public int EngineVersion { get; set; }
    public IReadOnlyList<ChordEvent> Chords { get; set; } = [];
    public IReadOnlyList<KeySegment> KeySegments { get; set; } = [];
    public IReadOnlyList<DownbeatMarker> Downbeats { get; set; } = [];
    public IReadOnlyList<StructureSegment> Sections { get; set; } = [];
    public string? ManualKeyOverride { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>「正在播放」页和弦可视化所需的合并展示状态。</summary>
public sealed record ChordDisplayState(
    bool HasAnalysis,
    bool IsFromCache,
    IReadOnlyList<ChordEvent> Chords,
    IReadOnlyList<KeySegment> KeySegments,
    IReadOnlyList<DownbeatMarker> Downbeats,
    string? ManualKeyOverride,
    string? EngineId,
    string? DeviceDescription = null,
    TimeSpan? Elapsed = null,
    IReadOnlyList<StructureSegment>? Sections = null,
    IReadOnlyList<long>? BeatsMs = null)
{
    public static ChordDisplayState Empty { get; } = new(
        false, false, [], [], [], null, null, null, null, [], null);
}

/// <summary>和弦缓存统计（供设置页「清空缓存 ▾」显示条目数）。</summary>
public sealed record ChordCacheStats(int TotalCount, int AnalyzedCount, int ManualKeyCount);

/// <summary>显卡探测结果（安装前体检与设置页展示）。</summary>
public sealed record ChordGpuInfo(
    bool HasNvidiaGpu,
    string DeviceName,
    long? VramMb,
    string? DriverVersion = null);

/// <summary>外置高精度和弦引擎的本地就绪状态。</summary>
public sealed record ChordEngineStatus(
    string EngineId,
    string DisplayName,
    bool IsInstalled,
    bool IsWorkerScriptPresent,
    string InstallDirectory,
    string? PythonExecutablePath,
    string? ModelDirectory,
    long InstalledSizeBytes,
    string? InstalledModelRevision,
    ChordGpuInfo Gpu,
    string SummaryText);

/// <summary>外置引擎一键安装的阶段进度与日志行。</summary>
public sealed record ChordEngineInstallProgress(
    int StepIndex,
    int StepCount,
    double Fraction,
    string Stage,
    string? LogLine = null);

/// <summary>已解析的结构化和弦（供经典/罗马数字格式化器共用）。</summary>
public sealed record ParsedChord(
    bool IsNoChord,
    int RootPitchClass,
    string RawQuality,
    string? OriginalRootName,
    int? BassPitchClass,
    int? BassIntervalSemitones,
    string? OriginalBassName)
{
    public static ParsedChord NoChord { get; } = new(true, -1, string.Empty, null, null, null, null);
}

/// <summary>已解析的调性信息（含关系大调基准主音）。</summary>
public sealed record ParsedKey(
    int RootPitchClass,
    string Mode,
    int RelativeMajorPitchClass,
    bool PrefersFlats,
    string CanonicalName)
{
    public bool IsMinor => string.Equals(Mode, "minor", StringComparison.OrdinalIgnoreCase);
    public bool IsMajor => string.Equals(Mode, "major", StringComparison.OrdinalIgnoreCase);
}

/// <summary>「正在播放」页和弦可视化的展示偏好（挂在 <see cref="VisualizationSettings.Chords"/> 下）。</summary>
public sealed class ChordDisplaySettings
{
    /// <summary>排版布局模式：默认多行小节网格（ChordTube 风格），可切换单行横向滚动时间轴。</summary>
    public ChordLayoutMode LayoutMode { get; set; } = ChordLayoutMode.MeasureGrid;

    /// <summary>双行显示的主行顺序：默认经典音名在上、罗马数字在下。</summary>
    public ChordPrimaryLine PrimaryLine { get; set; } = ChordPrimaryLine.ClassicFirst;

    /// <summary>罗马数字大小写风格：默认日系 / ChordTube 大写风格（IIm7 / VIm7）。</summary>
    public ChordRomanStyle RomanStyle { get; set; } = ChordRomanStyle.JapaneseUppercase;

    /// <summary>精简模式：折叠 9/11/13/add9 延伸音，保留基础三/七和弦与斜杠低音（纯展示切换，零重算）。</summary>
    public bool Simplified { get; set; }

    public ChordDisplaySettings Clone() => (ChordDisplaySettings)MemberwiseClone();

    public static ChordDisplaySettings Normalize(ChordDisplaySettings? settings)
    {
        var result = settings ?? new ChordDisplaySettings();
        if (!Enum.IsDefined(result.LayoutMode))
        {
            result.LayoutMode = ChordLayoutMode.MeasureGrid;
        }

        if (!Enum.IsDefined(result.PrimaryLine))
        {
            result.PrimaryLine = ChordPrimaryLine.ClassicFirst;
        }

        if (!Enum.IsDefined(result.RomanStyle))
        {
            result.RomanStyle = ChordRomanStyle.JapaneseUppercase;
        }

        return result;
    }
}

/// <summary>外置高精度和弦引擎的镜像与显存生命周期设置（挂在 <see cref="AppSettings.ChordEngine"/> 下）。</summary>
public sealed class ChordEngineSettings
{
    /// <summary>哨兵值：推理子进程与显存在程序关闭前始终保留，不按空闲时间自动退出。</summary>
    public const int KeepUntilExit = -1;

    /// <summary>下载镜像预设：默认国内镜像。</summary>
    public ChordMirrorPreset MirrorPreset { get; set; } = ChordMirrorPreset.ChinaMirror;

    /// <summary>自定义 PyPI Simple 源 URL（用于下载 uv wheel 与普通依赖）。</summary>
    public string CustomPypiIndexUrl { get; set; } = string.Empty;

    /// <summary>自定义 python-build-standalone 镜像 URL（UV_PYTHON_INSTALL_MIRROR）。</summary>
    public string CustomPythonMirrorUrl { get; set; } = string.Empty;

    /// <summary>自定义 PyTorch CUDA wheel 索引 URL。</summary>
    public string CustomPytorchIndexUrl { get; set; } = string.Empty;

    /// <summary>自定义 HuggingFace 端点 URL（HF_ENDPOINT）。</summary>
    public string CustomHuggingFaceEndpoint { get; set; } = string.Empty;

    /// <summary>
    /// 分析完成后空闲自动退出 Worker 子进程释放显存的秒数：
    /// <c>0</c> = 分析完立即释放；<c>60</c> / <c>300</c> / <c>600</c> = 空闲 1/5/10 分钟后释放；
    /// <see cref="KeepUntilExit"/>（<c>-1</c>）= 程序关闭前都保留。默认 60。
    /// </summary>
    public int IdleUnloadSeconds { get; set; } = 60;

    public ChordEngineSettings Clone() => (ChordEngineSettings)MemberwiseClone();

    public static ChordEngineSettings Normalize(ChordEngineSettings? settings)
    {
        var result = settings ?? new ChordEngineSettings();
        if (!Enum.IsDefined(result.MirrorPreset))
        {
            result.MirrorPreset = ChordMirrorPreset.ChinaMirror;
        }

        result.CustomPypiIndexUrl = NormalizeOptionalUrl(result.CustomPypiIndexUrl);
        result.CustomPythonMirrorUrl = NormalizeOptionalUrl(result.CustomPythonMirrorUrl);
        result.CustomPytorchIndexUrl = NormalizeOptionalUrl(result.CustomPytorchIndexUrl);
        result.CustomHuggingFaceEndpoint = NormalizeOptionalUrl(result.CustomHuggingFaceEndpoint);
        result.IdleUnloadSeconds = result.IdleUnloadSeconds switch
        {
            KeepUntilExit => KeepUntilExit,
            < KeepUntilExit => 0,
            > 600 => 600,
            _ => result.IdleUnloadSeconds
        };
        return result;
    }

    private static string NormalizeOptionalUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        var trimmed = url.Trim();
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
               (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            ? trimmed.TrimEnd('/')
            : string.Empty;
    }
}
