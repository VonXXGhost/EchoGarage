using EchoGarage.Core.Models;

namespace EchoGarage.Core.Services;

/// <summary>一次一键安装所使用的四段镜像解析结果（主/备镜像清单，ADR-039 §2.2）。</summary>
public sealed record ResolvedChordMirrors(
    IReadOnlyList<string> PypiIndexUrls,
    string? PythonInstallMirrorUrl,
    string PytorchIndexUrl,
    string? PytorchFallbackFindLinksUrl,
    string HuggingFaceEndpoint);

/// <summary>
/// 外置和弦引擎下载镜像目录与代理环境变量合成（纯 Core 逻辑，可单测）。
/// 2026-12-19 实测可用的国内镜像链条：清华/阿里云 PyPI、npmmirror python-build-standalone、
/// 南大/阿里云 PyTorch cu126 轮子、hf-mirror.com。
/// </summary>
public static class ChordMirrorCatalog
{
    public const string OfficialPypiIndex = "https://pypi.org/simple";
    public const string OfficialPytorchCu126Index = "https://download.pytorch.org/whl/cu126";
    public const string OfficialHuggingFaceEndpoint = "https://huggingface.co";

    public const string ChinaPrimaryPypiIndex = "https://pypi.tuna.tsinghua.edu.cn/simple";
    public const string ChinaFallbackPypiIndex = "https://mirrors.aliyun.com/pypi/simple";
    public const string ChinaPythonStandaloneMirror = "https://registry.npmmirror.com/-/binary/python-build-standalone";
    public const string ChinaPrimaryPytorchCu126Index = "https://mirror.nju.edu.cn/pytorch/whl/cu126";
    public const string ChinaFallbackPytorchCu126FindLinks = "https://mirrors.aliyun.com/pytorch-wheels/cu126/";
    public const string ChinaHuggingFaceEndpoint = "https://hf-mirror.com";

    /// <summary>按用户设置解析四段下载源（自定义项为空时自动回退至国内镜像默认值，避免空地址报错）。</summary>
    public static ResolvedChordMirrors Resolve(ChordEngineSettings? settings)
    {
        var normalized = ChordEngineSettings.Normalize(settings);
        return normalized.MirrorPreset switch
        {
            ChordMirrorPreset.Official => new ResolvedChordMirrors(
                PypiIndexUrls: [OfficialPypiIndex],
                PythonInstallMirrorUrl: null,
                PytorchIndexUrl: OfficialPytorchCu126Index,
                PytorchFallbackFindLinksUrl: null,
                HuggingFaceEndpoint: OfficialHuggingFaceEndpoint),

            ChordMirrorPreset.Custom => new ResolvedChordMirrors(
                PypiIndexUrls: !string.IsNullOrEmpty(normalized.CustomPypiIndexUrl)
                    ? [normalized.CustomPypiIndexUrl, ChinaPrimaryPypiIndex]
                    : [ChinaPrimaryPypiIndex, ChinaFallbackPypiIndex],
                PythonInstallMirrorUrl: !string.IsNullOrEmpty(normalized.CustomPythonMirrorUrl)
                    ? normalized.CustomPythonMirrorUrl
                    : ChinaPythonStandaloneMirror,
                PytorchIndexUrl: !string.IsNullOrEmpty(normalized.CustomPytorchIndexUrl)
                    ? normalized.CustomPytorchIndexUrl
                    : ChinaPrimaryPytorchCu126Index,
                PytorchFallbackFindLinksUrl: !string.IsNullOrEmpty(normalized.CustomPytorchIndexUrl)
                    ? null
                    : ChinaFallbackPytorchCu126FindLinks,
                HuggingFaceEndpoint: !string.IsNullOrEmpty(normalized.CustomHuggingFaceEndpoint)
                    ? normalized.CustomHuggingFaceEndpoint
                    : ChinaHuggingFaceEndpoint),

            _ => new ResolvedChordMirrors(
                PypiIndexUrls: [ChinaPrimaryPypiIndex, ChinaFallbackPypiIndex],
                PythonInstallMirrorUrl: ChinaPythonStandaloneMirror,
                PytorchIndexUrl: ChinaPrimaryPytorchCu126Index,
                PytorchFallbackFindLinksUrl: ChinaFallbackPytorchCu126FindLinks,
                HuggingFaceEndpoint: ChinaHuggingFaceEndpoint)
        };
    }

    /// <summary>生成子进程（uv / Python）应注入的代理环境变量变更表（值为 null 表示显式移除）。</summary>
    public static IReadOnlyDictionary<string, string?> BuildProxyEnvironmentOverrides(NetworkSettings? network)
    {
        var normalized = NetworkSettings.Normalize(network);
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        switch (normalized.ProxyMode)
        {
            case WebProxyMode.Direct:
                result["HTTP_PROXY"] = null;
                result["HTTPS_PROXY"] = null;
                result["ALL_PROXY"] = null;
                result["http_proxy"] = null;
                result["https_proxy"] = null;
                result["all_proxy"] = null;
                break;

            case WebProxyMode.Custom:
                if (NetworkSettings.TryNormalizeProxyUrl(normalized.CustomProxyUrl, out var proxyUrl))
                {
                    result["HTTP_PROXY"] = proxyUrl;
                    result["HTTPS_PROXY"] = proxyUrl;
                    result["http_proxy"] = proxyUrl;
                    result["https_proxy"] = proxyUrl;
                }

                break;

            default:
                // System 模式保持继承系统 / 进程代理环境变量，不额外覆写。
                break;
        }

        return result;
    }

    public static string FormatPresetSummary(ChordMirrorPreset preset) => preset switch
    {
        ChordMirrorPreset.ChinaMirror => "国内镜像（清华 PyPI / npmmirror / 南大与阿里云 PyTorch / hf-mirror）",
        ChordMirrorPreset.Official => "官方直连（PyPI / GitHub / PyTorch / HuggingFace）",
        ChordMirrorPreset.Custom => "自定义镜像源",
        _ => "国内镜像"
    };
}
