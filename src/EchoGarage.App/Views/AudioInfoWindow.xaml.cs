using System.Text;
using System.Windows;
using System.Windows.Input;
using EchoGarage.Core.Models;

namespace EchoGarage.App.Views;

/// <summary>
/// 「音频信息」窗口：以 Poweramp 风格的纵向管线展示当前歌曲从文件到设备的完整音频处理路径。
/// 段落与说明文字由 <see cref="EchoGarage.Core.Services.AudioPipelineFormatter"/> 生成，
/// 窗口只负责呈现；所有颜色走主题令牌，支持运行中热切换主题。
/// </summary>
public partial class AudioInfoWindow : ThemedWindow
{
    private readonly AudioPipelineReport _report;
    private readonly string _trackTitle;
    private readonly string _trackSubtitle;
    private int _copyFeedbackVersion;
    private bool _closed;

    public AudioInfoWindow(AudioPipelineReport report, string? trackTitle, string? trackSubtitle)
    {
        _report = report;
        _trackTitle = string.IsNullOrWhiteSpace(trackTitle) ? "未在播放" : trackTitle;
        _trackSubtitle = trackSubtitle ?? string.Empty;

        InitializeComponent();

        var stages = new List<AudioStageEntry>(report.Stages.Count);
        for (var index = 0; index < report.Stages.Count; index++)
        {
            stages.Add(new AudioStageEntry(report.Stages[index], index > 0));
        }

        DataContext = new AudioInfoModel(
            _trackTitle,
            _trackSubtitle,
            report.Summary,
            stages);

        if (!string.IsNullOrWhiteSpace(report.Hint))
        {
            HintText.Text = report.Hint;
            HintText.Visibility = Visibility.Visible;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        base.OnClosed(e);
    }

    private async void OnCopyReportClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(BuildDiagnosticReportText());
        }
        catch
        {
            return;
        }

        var version = ++_copyFeedbackVersion;
        CopyReportButton.Content = "已复制";
        await Task.Delay(1500);
        if (!_closed && version == _copyFeedbackVersion)
        {
            CopyReportButton.Content = "复制诊断信息";
        }
    }

    private string BuildDiagnosticReportText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"曲目：{_trackTitle}");
        if (!string.IsNullOrWhiteSpace(_trackSubtitle))
        {
            sb.AppendLine($"信息：{_trackSubtitle}");
        }

        if (!string.IsNullOrWhiteSpace(_report.Summary))
        {
            sb.AppendLine($"摘要：{_report.Summary}");
        }

        foreach (var stage in _report.Stages)
        {
            sb.AppendLine();
            sb.AppendLine($"[{stage.Title}] {stage.Headline}");
            foreach (var detail in stage.Details)
            {
                sb.AppendLine($"  {detail.Label}: {detail.Value}");
            }
        }

        if (!string.IsNullOrWhiteSpace(_report.Hint))
        {
            sb.AppendLine();
            sb.AppendLine($"提示：{_report.Hint}");
        }

        return sb.ToString().TrimEnd();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }
}

/// <summary>一段管线的展示条目；<see cref="HasConnectorAbove"/> 控制段前“↓”连接符。</summary>
public sealed record AudioStageEntry(
    string Title,
    string Headline,
    IReadOnlyList<AudioPipelineDetail> Details,
    bool HasConnectorAbove)
{
    public AudioStageEntry(AudioPipelineStage stage, bool hasConnectorAbove)
        : this(stage.Title, stage.Headline, stage.Details, hasConnectorAbove)
    {
    }
}

/// <summary>窗口数据上下文（record，纯展示属性）。</summary>
public sealed record AudioInfoModel(
    string TrackTitle,
    string TrackSubtitle,
    string Summary,
    IReadOnlyList<AudioStageEntry> Stages);
