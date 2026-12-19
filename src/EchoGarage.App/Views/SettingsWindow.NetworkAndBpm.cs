using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App.Views;

public partial class SettingsWindow
{
    private bool _loadingWebSettings;
    private bool _loadingVisualizer;
    private bool _loadingBpmSettings;
    private bool _testingWebConnection;

    // =====================================================================
    // BPM measurement & model guidance (ADR-034)
    // =====================================================================

    private void PopulateBpmSettings()
    {
        _loadingBpmSettings = true;
        try
        {
            var bpm = BpmSettings.Normalize(_host.Settings.Current.Bpm);
            _host.Settings.Current.Bpm = bpm;
            SelectComboTag(BpmModelBox, bpm.PreferredModel.ToString());
            SelectComboTag(BpmDecimalPlacesBox, bpm.DecimalPlaces.ToString(CultureInfo.InvariantCulture));
            SelectComboNearest(BpmIdleUnloadBox, bpm.IdleUnloadSeconds);
            BpmUseGpuCheck.IsChecked = bpm.UseGpuAcceleration;
            BpmWriteToFileDefaultCheck.IsChecked = bpm.WriteToFileByDefault;
            BpmRoundId3Check.IsChecked = bpm.RoundId3BpmToInteger;
            BpmFinal0GuideText.Text =
                $"1. 从社区 MIT 镜像下载 {BpmFormatter.Final0FileName}（约 80 MB，SHA-256 前缀 {BpmFormatter.Final0ExpectedSha256[..12]}…）；\n" +
                $"2. 将文件放入：{_host.Paths.ModelsDirectory}\n" +
                $"3. 点击「重新检测」并将上方识别模型切到 final0 即可生效（无需重启）。";
            BpmGuideFeedbackText.Visibility = Visibility.Collapsed;
            RefreshBpmModelStatus();
        }
        finally
        {
            _loadingBpmSettings = false;
        }
    }

    private void RefreshBpmModelStatus()
    {
        var status = _host.Bpm.GetModelStatus();
        var smallState = status.Small0.Installed ? "已内置就绪" : "缺失（请检查 tools\\models）";
        var finalState = status.Final0.Installed ? "已安装就绪" : "未安装（将自动回退内置 small0）";
        var activeName = status.EffectiveModel == BpmModelKind.Final0 ? "final0" : "small0";
        BpmModelStatusText.Text =
            $"内置 small0：{smallState} · 可选 final0：{finalState} · 当前实际生效：{activeName}。";
    }

    private void OnBpmModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingBpmSettings)
        {
            return;
        }

        var bpm = _host.Settings.Current.Bpm;
        bpm.PreferredModel = ReadEnumTag(BpmModelBox, BpmModelKind.Small0);
        SaveSettings();
        _host.Bpm.UnloadRuntime();
        RefreshBpmModelStatus();
        var status = _host.Bpm.GetModelStatus();
        if (bpm.PreferredModel == BpmModelKind.Final0 && !status.Final0.Installed)
        {
            ShowBpmGuideFeedback("尚未检测到 beat_this_final0.onnx：把文件放入模型目录并点「重新检测」前，测量会自动使用内置 small0。");
        }
        else
        {
            BpmGuideFeedbackText.Visibility = Visibility.Collapsed;
        }
    }

    private void OnBpmRuntimeChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingBpmSettings)
        {
            return;
        }

        _host.Settings.Current.Bpm.UseGpuAcceleration = BpmUseGpuCheck.IsChecked == true;
        SaveSettings();
        _host.Bpm.UnloadRuntime();
    }

    private void OnBpmSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingBpmSettings)
        {
            return;
        }

        var bpm = _host.Settings.Current.Bpm;
        bpm.DecimalPlaces = ReadIntTag(BpmDecimalPlacesBox, 1);
        bpm.IdleUnloadSeconds = ReadIntTag(BpmIdleUnloadBox, 60);
        bpm.WriteToFileByDefault = BpmWriteToFileDefaultCheck.IsChecked == true;
        bpm.RoundId3BpmToInteger = BpmRoundId3Check.IsChecked == true;
        BpmSettings.Normalize(bpm);
        SaveSettings();
        _vm.RefreshNowPlayingBpmDisplay();
    }

    private void OnOpenBpmModelsFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_host.Paths.ModelsDirectory);
            OpenFolder(_host.Paths.ModelsDirectory);
        }
        catch (Exception ex)
        {
            ShowBpmGuideFeedback($"无法创建或打开模型目录：{ex.Message}");
        }
    }

    private void OnRedetectBpmModels(object sender, RoutedEventArgs e)
    {
        _host.Bpm.UnloadRuntime();
        RefreshBpmModelStatus();
        var status = _host.Bpm.GetModelStatus();
        ShowBpmGuideFeedback(status.Final0.Installed
            ? $"已检测到 {BpmFormatter.Final0FileName}（{status.Final0.ResolvedPath}）。"
            : $"未在 {_host.Paths.ModelsDirectory} 中检测到有效的 {BpmFormatter.Final0FileName}。");
    }

    private void OnOpenBpmDownloadPage(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(BpmFormatter.ModelRepoUrl)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowBpmGuideFeedback($"无法打开浏览器：{ex.Message}");
        }
    }

    private void OnCopyBpmDownloadUrl(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(BpmFormatter.Final0DownloadUrl);
            ShowBpmGuideFeedback($"已复制下载链接：{BpmFormatter.Final0DownloadUrl}");
        }
        catch (Exception ex)
        {
            ShowBpmGuideFeedback($"复制链接失败：{ex.Message}");
        }
    }

    private void ShowBpmGuideFeedback(string message)
    {
        BpmGuideFeedbackText.Text = message;
        BpmGuideFeedbackText.Visibility = Visibility.Visible;
        SetBpmGuideExpanded(true);
    }

    private void OnToggleBpmGuide(object sender, RoutedEventArgs e) =>
        SetBpmGuideExpanded(BpmGuidePanel.Visibility != Visibility.Visible);

    private void SetBpmGuideExpanded(bool expanded)
    {
        BpmGuidePanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        BpmGuideToggleButton.Content = expanded ? "收起指引 ▴" : "安装指引 ▾";
    }

    // =====================================================================
    // Network & Web tags (ADR-022)
    // =====================================================================

    private void PopulateWebTagSettings()
    {
        _loadingWebSettings = true;
        try
        {
            var network = _host.Settings.Current.Network;
            ProxyModeBox.SelectedIndex = network.ProxyMode switch
            {
                WebProxyMode.Direct => 1,
                WebProxyMode.Custom => 2,
                _ => 0
            };
            ProxyUrlBox.Text = network.CustomProxyUrl;
            ProxyUrlBox.IsEnabled = network.ProxyMode == WebProxyMode.Custom;
            AppleMusicSourceCheck.IsChecked = _host.Settings.Current.WebTags.EnabledSourceIds
                .Contains(WebTagSourceIds.AppleMusicJp, StringComparer.OrdinalIgnoreCase);
            UpdateProxyHint();
        }
        finally
        {
            _loadingWebSettings = false;
        }
    }

    private WebProxyMode SelectedProxyMode => (ProxyModeBox.SelectedItem as ComboBoxItem)?.Tag switch
    {
        "Direct" => WebProxyMode.Direct,
        "Custom" => WebProxyMode.Custom,
        _ => WebProxyMode.System
    };

    private void UpdateProxyHint()
    {
        var mode = SelectedProxyMode;
        ProxyUrlBox.IsEnabled = mode == WebProxyMode.Custom;
        var invalid = mode == WebProxyMode.Custom &&
                      !NetworkSettings.TryNormalizeProxyUrl(ProxyUrlBox.Text, out _);
        ProxyHintText.Text = invalid
            ? "请输入以 http:// 或 https:// 开头的代理地址，例如 http://127.0.0.1:7890。"
            : string.Empty;
        ProxyHintText.Visibility = invalid ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnProxyModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingWebSettings)
        {
            return;
        }

        UpdateProxyHint();
        var network = _host.Settings.Current.Network;
        network.ProxyMode = SelectedProxyMode;
        if (network.ProxyMode != WebProxyMode.Custom ||
            NetworkSettings.TryNormalizeProxyUrl(network.CustomProxyUrl, out _))
        {
            SaveSettings();
        }
    }

    private void OnProxyUrlChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingWebSettings)
        {
            return;
        }

        var network = _host.Settings.Current.Network;
        network.CustomProxyUrl = ProxyUrlBox.Text.Trim();
        UpdateProxyHint();
        if (network.ProxyMode == WebProxyMode.Custom)
        {
            if (NetworkSettings.TryNormalizeProxyUrl(network.CustomProxyUrl, out var normalized))
            {
                network.CustomProxyUrl = normalized;
                QueueSettingsSave();
            }
        }
        else
        {
            QueueSettingsSave();
        }
    }

    private void OnWebSourceChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingWebSettings)
        {
            return;
        }

        if (AppleMusicSourceCheck.IsChecked != true)
        {
            // 第一阶段只有一个源：取消后 Normalize 会重新启用，直接恢复勾选并提示。
            _loadingWebSettings = true;
            AppleMusicSourceCheck.IsChecked = true;
            _loadingWebSettings = false;
            WebConnectionStatusText.Text = "至少需要保留一个 Web 标签源。";
            return;
        }

        var settings = _host.Settings.Current.WebTags;
        if (!settings.EnabledSourceIds.Contains(WebTagSourceIds.AppleMusicJp, StringComparer.OrdinalIgnoreCase))
        {
            settings.EnabledSourceIds.Add(WebTagSourceIds.AppleMusicJp);
        }

        settings.DefaultSourceId = WebTagSourceIds.AppleMusicJp;
        SaveSettings();
        WebConnectionStatusText.Text = string.Empty;
    }

    private async void OnTestWebConnection(object sender, RoutedEventArgs e)
    {
        if (_testingWebConnection || _closed)
        {
            return;
        }

        var mode = SelectedProxyMode;
        string? normalized = null;
        if (mode == WebProxyMode.Custom)
        {
            if (!NetworkSettings.TryNormalizeProxyUrl(ProxyUrlBox.Text, out var validProxy))
            {
                WebConnectionStatusText.Text = "代理地址无效，请输入 http:// 或 https:// 地址。";
                return;
            }

            normalized = validProxy;
        }

        var network = _host.Settings.Current.Network;
        network.ProxyMode = mode;
        if (normalized is not null)
        {
            network.CustomProxyUrl = normalized;
        }

        SaveSettings();
        _testingWebConnection = true;
        TestWebConnectionButton.IsEnabled = false;
        WebConnectionStatusText.Text = "正在连接 Apple Music…";
        try
        {
            var result = await _host.WebTags.TestConnectionAsync(
                WebTagSourceIds.AppleMusicJp, _windowCts.Token);
            if (_closed)
            {
                return;
            }

            WebConnectionStatusText.Text = result.Success
                ? $"连接成功（{result.Elapsed.TotalMilliseconds:F0} ms）"
                : $"连接失败：{result.Message}";
        }
        catch (OperationCanceledException)
        {
            // Window closed while testing connection.
        }
        catch (Exception ex)
        {
            _host.Logger.Warn($"Web tag connection test failed: {ex.Message}");
            if (!_closed)
            {
                WebConnectionStatusText.Text = $"连接失败：{ex.Message}";
            }
        }
        finally
        {
            _testingWebConnection = false;
            if (!_closed)
            {
                TestWebConnectionButton.IsEnabled = true;
            }
        }
    }

    // =====================================================================
    // Playback visualizer (ADR-023)
    // =====================================================================

    /// <summary>
    /// 把配置里的播放可视化参数播种到控件。控件只列出推荐的取值集合，若磁盘上的值不在集合内
    /// （例如手工改过 settings.json），就选中数值最接近的一项。
    /// </summary>
    private void PopulateVisualizer()
    {
        var visualization = _host.Settings.Current.Visualization;
        var spectrum = visualization.Spectrum;

        _loadingVisualizer = true;
        try
        {
            SelectComboTag(VisualizerKindBox, visualization.Kind.ToString());
            SelectComboTag(NowPlayingVisualizerKindBox, visualization.NowPlayingKind.ToString());
            SelectComboTag(VisualizerFrameRateBox, visualization.FrameRateLimit.ToString());
            SelectComboNearest(SpectrumBandBox, spectrum.BandCount);
            SelectComboNearest(SpectrumFftBox, spectrum.FftSize);
            SelectComboNearest(SpectrumMinFreqBox, spectrum.MinFrequency);
            SelectComboNearest(SpectrumMaxFreqBox, spectrum.MaxFrequency);
            SelectComboTag(SpectrumSummationBox, spectrum.Summation.ToString());
            SelectComboNearest(SpectrumFloorBox, spectrum.FloorDb);
            SelectComboNearest(SpectrumSlopeBox, spectrum.SlopeDbPerOctave);
            SelectComboNearest(SpectrumReleaseBox, spectrum.ReleaseDbPerSecond);
            SelectComboNearest(SpectrumPeakHoldBox, spectrum.PeakHoldMs);
            SpectrumPeakShowCheck.IsChecked = spectrum.ShowPeaks;
            SpectrumGraticuleCheck.IsChecked = spectrum.ShowGraticule;
            SpectrumFrequencyLabelsCheck.IsChecked = spectrum.ShowFrequencyLabels;
        }
        finally
        {
            _loadingVisualizer = false;
        }
    }

    private void OnVisualizerComboChanged(object sender, SelectionChangedEventArgs e) => ApplyVisualizer();

    private void OnVisualizerToggleChanged(object sender, RoutedEventArgs e) => ApplyVisualizer();

    /// <summary>从控件读回全部可视化参数，规范化后保存并让右栏立即生效。</summary>
    private void ApplyVisualizer()
    {
        if (_loadingVisualizer)
        {
            return;
        }

        var visualization = _host.Settings.Current.Visualization;
        var spectrum = visualization.Spectrum;

        visualization.Kind = ReadEnumTag(VisualizerKindBox, VisualizerKind.Spectrum);
        visualization.NowPlayingKind = ReadEnumTag(NowPlayingVisualizerKindBox, NowPlayingVisualizerKind.FollowGlobal);
        visualization.FrameRateLimit = ReadEnumTag(VisualizerFrameRateBox, VisualizerFrameRate.Unlimited);
        spectrum.BandCount = ReadIntTag(SpectrumBandBox, spectrum.BandCount);
        spectrum.FftSize = ReadIntTag(SpectrumFftBox, spectrum.FftSize);
        spectrum.MinFrequency = ReadDoubleTag(SpectrumMinFreqBox, spectrum.MinFrequency);
        spectrum.MaxFrequency = ReadDoubleTag(SpectrumMaxFreqBox, spectrum.MaxFrequency);
        spectrum.Summation = ReadEnumTag(SpectrumSummationBox, SpectrumSummation.Rms);
        spectrum.FloorDb = ReadDoubleTag(SpectrumFloorBox, spectrum.FloorDb);
        spectrum.SlopeDbPerOctave = ReadDoubleTag(SpectrumSlopeBox, spectrum.SlopeDbPerOctave);
        spectrum.ReleaseDbPerSecond = ReadDoubleTag(SpectrumReleaseBox, spectrum.ReleaseDbPerSecond);
        spectrum.ShowPeaks = SpectrumPeakShowCheck.IsChecked == true;
        spectrum.PeakHoldMs = ReadDoubleTag(SpectrumPeakHoldBox, spectrum.PeakHoldMs);
        spectrum.ShowGraticule = SpectrumGraticuleCheck.IsChecked == true;
        spectrum.ShowFrequencyLabels = SpectrumFrequencyLabelsCheck.IsChecked == true;

        // 参数之间互相约束（频率上下限比例、FFT 取值等）统一交给 Normalize 裁决，
        // 然后回填控件，保证界面显示的值与频谱引擎实际使用的值一致。
        VisualizationSettings.Normalize(visualization);
        PopulateVisualizer();
        _vm.RefreshVisualizer();
        SaveSettings();
    }

    private void OnResetVisualizerSettings(object sender, RoutedEventArgs e)
    {
        _host.Settings.Current.Visualization = new VisualizationSettings();
        PopulateVisualizer();
        PopulateChordSettings();
        _vm.RefreshVisualizer();
        SaveSettings();
    }

    private static void SelectComboTag(ComboBox box, string tag)
    {
        foreach (var item in box.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = item;
                return;
            }
        }

        box.SelectedIndex = 0;
    }

    private static void SelectComboNearest(ComboBox box, double value)
    {
        ComboBoxItem? best = null;
        var bestDistance = double.MaxValue;
        foreach (var item in box.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is not string tag ||
                !double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out var candidate))
            {
                continue;
            }

            var distance = Math.Abs(candidate - value);
            if (best is not null && distance >= bestDistance)
            {
                continue;
            }

            best = item;
            bestDistance = distance;
        }

        if (best is not null)
        {
            box.SelectedItem = best;
        }
    }

    private static int ReadIntTag(ComboBox box, int fallback) =>
        box.SelectedItem is ComboBoxItem { Tag: string tag } &&
        int.TryParse(tag, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;

    private static double ReadDoubleTag(ComboBox box, double fallback) =>
        box.SelectedItem is ComboBoxItem { Tag: string tag } &&
        double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;

    private static T ReadEnumTag<T>(ComboBox box, T fallback) where T : struct, Enum =>
        box.SelectedItem is ComboBoxItem { Tag: string tag } && Enum.TryParse<T>(tag, out var value)
            ? value
            : fallback;
}
