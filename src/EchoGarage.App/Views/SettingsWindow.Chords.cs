using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App.Views;

public partial class SettingsWindow
{
    private bool _loadingChordSettings;
    private CancellationTokenSource? _chordInstallCts;
    private bool _isChordEngineBusy;
    private readonly StringBuilder _chordInstallLog = new();

    // =====================================================================
    // 和弦分析显示设置与外置 SheetSage2 引擎一键镜像安装（ADR-039）
    // =====================================================================

    public void OpenChordSettingsSection()
    {
        SelectPage("Playback");
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (ChordEngineSectionHeader is null)
            {
                return;
            }

            // 查找外层 ScrollViewer 并滚动至和弦引擎卡片，保证完整可见（而非只露出标题一行）。
            DependencyObject? node = ChordEngineSectionHeader;
            while (node is not null && node is not ScrollViewer)
            {
                node = System.Windows.Media.VisualTreeHelper.GetParent(node);
            }

            if (node is ScrollViewer scroll)
            {
                scroll.UpdateLayout();
                scroll.ScrollToEnd();
            }
            else
            {
                ChordEngineSectionHeader.BringIntoView();
            }
        }));
    }

    private void PopulateChordSettings()
    {
        _loadingChordSettings = true;
        try
        {
            var display = ChordDisplaySettings.Normalize(_host.Settings.Current.Visualization.Chords);
            _host.Settings.Current.Visualization.Chords = display;
            SelectComboTag(ChordLayoutModeBox, display.LayoutMode.ToString());
            SelectComboTag(ChordPrimaryLineBox, display.PrimaryLine.ToString());
            SelectComboTag(ChordRomanStyleBox, display.RomanStyle.ToString());
            SelectComboTag(ChordDetailBox, display.Simplified ? "Simplified" : "Full");

            var engine = ChordEngineSettings.Normalize(_host.Settings.Current.ChordEngine);
            _host.Settings.Current.ChordEngine = engine;
            SelectComboNearest(ChordIdleUnloadBox, engine.IdleUnloadSeconds);
            ChordPreAnalyzeNextCheck.IsChecked = engine.PreAnalyzeNextTrack;
            SelectComboTag(ChordMirrorPresetBox, engine.MirrorPreset.ToString());
            ChordCustomPypiBox.Text = engine.CustomPypiIndexUrl;
            ChordCustomPythonBox.Text = engine.CustomPythonMirrorUrl;
            ChordCustomPytorchBox.Text = engine.CustomPytorchIndexUrl;
            ChordCustomHfBox.Text = engine.CustomHuggingFaceEndpoint;
            UpdateCustomMirrorsVisibility();

            RefreshChordEngineStatusAsync();
        }
        finally
        {
            _loadingChordSettings = false;
        }
    }

    private async void RefreshChordEngineStatusAsync()
    {
        try
        {
            var status = await Task.Run(() => _host.ChordEngine.GetStatus());
            if (_closed)
            {
                return;
            }

            ApplyChordEngineStatusToUi(status);
        }
        catch (Exception ex)
        {
            _host.Logger.Debug($"Querying chord engine status failed: {ex.Message}");
        }
    }

    private void ApplyChordEngineStatusToUi(ChordEngineStatus status)
    {
        var gpu = status.Gpu;
        ChordGpuStatusText.Text = gpu.HasNvidiaGpu
            ? $"显卡检测：{gpu.DeviceName}" + (gpu.VramMb is > 0 ? $"（{gpu.VramMb.Value / 1024.0:0.0} GB VRAM · 支持 CUDA BF16）" : "（支持 CUDA）")
            : "显卡检测：未检测到 NVIDIA CUDA 独显（不推荐纯 CPU 运行 SheetSage2，推理耗时将显著增加）";

        ChordEngineStatusText.Text = $"引擎状态：{status.SummaryText} · 目录：{status.InstallDirectory}";
        if (!_isChordEngineBusy)
        {
            ChordInstallButton.Content = status.IsInstalled ? "重新安装 / 修复引擎" : "一键安装引擎与模型";
            ChordVerifyButton.IsEnabled = status.IsInstalled;
            ChordUninstallButton.IsEnabled = status.IsInstalled || Directory.Exists(status.InstallDirectory);
        }
    }

    private void UpdateCustomMirrorsVisibility()
    {
        var preset = ReadEnumTag(ChordMirrorPresetBox, ChordMirrorPreset.ChinaMirror);
        ChordCustomMirrorsPanel.Visibility = preset == ChordMirrorPreset.Custom
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnChordDisplayComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingChordSettings)
        {
            return;
        }

        var display = _host.Settings.Current.Visualization.Chords;
        display.LayoutMode = ReadEnumTag(ChordLayoutModeBox, ChordLayoutMode.MeasureGrid);
        display.PrimaryLine = ReadEnumTag(ChordPrimaryLineBox, ChordPrimaryLine.ClassicFirst);
        display.RomanStyle = ReadEnumTag(ChordRomanStyleBox, ChordRomanStyle.JapaneseUppercase);
        display.Simplified = string.Equals((ChordDetailBox.SelectedItem as ComboBoxItem)?.Tag as string, "Simplified", StringComparison.OrdinalIgnoreCase);
        ChordDisplaySettings.Normalize(display);
        _vm.RefreshChordDisplayPreferences();
        SaveSettings();
    }

    private void OnChordEngineOptionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingChordSettings)
        {
            return;
        }

        var engine = _host.Settings.Current.ChordEngine;
        engine.IdleUnloadSeconds = ReadIntTag(ChordIdleUnloadBox, 60);
        ChordEngineSettings.Normalize(engine);
        SaveSettings();
    }

    private void OnChordEngineToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingChordSettings)
        {
            return;
        }

        _host.Settings.Current.ChordEngine.PreAnalyzeNextTrack = ChordPreAnalyzeNextCheck.IsChecked == true;
        SaveSettings();
    }

    private void OnChordMirrorPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingChordSettings)
        {
            return;
        }

        _host.Settings.Current.ChordEngine.MirrorPreset = ReadEnumTag(ChordMirrorPresetBox, ChordMirrorPreset.ChinaMirror);
        UpdateCustomMirrorsVisibility();
        SaveSettings();
    }

    private void OnChordCustomMirrorChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingChordSettings)
        {
            return;
        }

        var engine = _host.Settings.Current.ChordEngine;
        engine.CustomPypiIndexUrl = ChordCustomPypiBox.Text.Trim();
        engine.CustomPythonMirrorUrl = ChordCustomPythonBox.Text.Trim();
        engine.CustomPytorchIndexUrl = ChordCustomPytorchBox.Text.Trim();
        engine.CustomHuggingFaceEndpoint = ChordCustomHfBox.Text.Trim();
        QueueSettingsSave();
    }

    private async void OnChordInstallOrCancelClick(object sender, RoutedEventArgs e)
    {
        if (_isChordEngineBusy)
        {
            try
            {
                _chordInstallCts?.Cancel();
            }
            catch
            {
                // Ignore cancel race.
            }

            ChordInstallStageText.Text = "正在取消安装…";
            return;
        }

        // 先落盘镜像配置，确保安装器读到最新 URL。
        _host.Settings.Current.ChordEngine = ChordEngineSettings.Normalize(_host.Settings.Current.ChordEngine);
        SaveSettings();

        var gpu = _host.ChordEngine.ProbeHardware();
        var mirrorSummary = ChordMirrorCatalog.FormatPresetSummary(_host.Settings.Current.ChordEngine.MirrorPreset);
        var gpuWarning = gpu.HasNvidiaGpu
            ? $"检测到显卡：{gpu.DeviceName}" + (gpu.VramMb is > 0 ? $"（{gpu.VramMb.Value / 1024.0:0.0} GB）" : string.Empty)
            : "⚠️ 警告：当前未检测到 NVIDIA CUDA 独显，纯 CPU 推理每首歌可能需要数分钟！";

        var confirmMsg =
            $"即将一键隔离安装外置高精度和弦引擎（SheetSage2）：\n\n" +
            $"· {gpuWarning}\n" +
            $"· 下载源：{mirrorSummary}\n" +
            $"· 安装目录：{_host.Paths.ChordEngineDirectory}\n" +
            $"· 磁盘需求：安装期间需约 8 GB 临时空间，合并 BF16 后约占 4.5 GB\n" +
            $"· 许可提示：上游模型权重（m-a-p/SheetSage2 与 MERT-v2-FullSong）采用 CC BY-NC 4.0 非商用协议，仅供个人非商业使用。\n\n" +
            $"确认开始安装？";

        if (ThemedMessageWindow.Show(this, confirmMsg, "一键安装和弦分析引擎", MessageBoxButton.OKCancel,
                gpu.HasNvidiaGpu ? MessageBoxImage.Question : MessageBoxImage.Warning) != MessageBoxResult.OK)
        {
            return;
        }

        _chordInstallLog.Clear();
        ChordInstallLogBox.Text = string.Empty;
        ChordInstallProgressBar.Value = 0;
        ChordInstallStageText.Text = "正在初始化安装任务…";
        ChordInstallProgressPanel.Visibility = Visibility.Visible;
        ChordEngineFeedbackText.Visibility = Visibility.Collapsed;

        SetChordEngineBusy(true);
        var cts = new CancellationTokenSource();
        _chordInstallCts = cts;

        var progress = new Progress<ChordEngineInstallProgress>(p =>
        {
            if (_closed)
            {
                return;
            }

            ChordInstallProgressBar.Value = Math.Clamp(p.Fraction, 0, 1);
            ChordInstallStageText.Text = $"{p.Stage}（{p.Fraction * 100:0}%）";
            if (!string.IsNullOrWhiteSpace(p.LogLine))
            {
                if (_chordInstallLog.Length > 24_000)
                {
                    _chordInstallLog.Remove(0, 8_000);
                }

                _chordInstallLog.AppendLine(p.LogLine);
                ChordInstallLogBox.Text = _chordInstallLog.ToString();
                ChordInstallLogBox.ScrollToEnd();
            }
        });

        try
        {
            var status = await _host.ChordEngine.InstallAsync(progress, cts.Token);
            if (_closed)
            {
                return;
            }

            ApplyChordEngineStatusToUi(status);
            ShowChordFeedback("SheetSage2 高精度和弦引擎安装完成！切到「正在播放」页的「和弦」模式即可自动分析。");
            _vm.RefreshChordEngineState(reloadCurrentTrack: true);
        }
        catch (OperationCanceledException)
        {
            if (!_closed)
            {
                ShowChordFeedback("已取消安装（未完成的缓存可再次点击一键安装续传，或点「一键卸载」彻底清理）。");
                RefreshChordEngineStatusAsync();
            }
        }
        catch (ChordAnalysisException ex)
        {
            _host.Logger.Error($"Chord engine installation failed in Settings UI: {ex.FriendlyMessage}", ex.InnerException);
            if (!_closed)
            {
                ShowChordFeedback($"安装失败：{ex.FriendlyMessage}");
                RefreshChordEngineStatusAsync();
            }
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Chord engine installation failed", ex);
            if (!_closed)
            {
                ShowChordFeedback($"安装失败：{ex.Message}");
                RefreshChordEngineStatusAsync();
            }
        }
        finally
        {
            if (ReferenceEquals(_chordInstallCts, cts))
            {
                _chordInstallCts = null;
            }

            cts.Dispose();
            if (!_closed)
            {
                SetChordEngineBusy(false);
                RefreshChordEngineStatusAsync();
            }
        }
    }

    private async void OnChordVerifyClick(object sender, RoutedEventArgs e)
    {
        if (_isChordEngineBusy)
        {
            return;
        }

        SetChordEngineBusy(true);
        ShowChordFeedback("正在验证 Python、PyTorch CUDA 与离线模型完整性…");
        try
        {
            var (ok, message) = await _host.ChordEngine.VerifyAsync(_windowCts.Token);
            if (!_closed)
            {
                ShowChordFeedback(ok ? message : $"⚠️ {message}");
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                ShowChordFeedback($"验证失败：{ex.Message}");
            }
        }
        finally
        {
            if (!_closed)
            {
                SetChordEngineBusy(false);
                RefreshChordEngineStatusAsync();
            }
        }
    }

    private void OnOpenChordEngineFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_host.Paths.ChordEngineDirectory);
            OpenFolder(_host.Paths.ChordEngineDirectory);
        }
        catch (Exception ex)
        {
            ShowChordFeedback($"无法打开引擎目录：{ex.Message}");
        }
    }

    private async void OnChordUninstallClick(object sender, RoutedEventArgs e)
    {
        if (_isChordEngineBusy)
        {
            return;
        }

        if (ThemedMessageWindow.Show(
                this,
                $"确定卸载外置和弦引擎并删除目录？\n\n{_host.Paths.ChordEngineDirectory}\n\n已分析并缓存在数据库中的和弦记录与手动调性校准会保留，不受影响。",
                "一键卸载和弦引擎",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning) != MessageBoxResult.OK)
        {
            return;
        }

        SetChordEngineBusy(true);
        ShowChordFeedback("正在停止推理进程并清理引擎目录…");
        try
        {
            await _host.ChordEngine.UninstallAsync(_windowCts.Token);
            if (!_closed)
            {
                ChordInstallProgressPanel.Visibility = Visibility.Collapsed;
                ShowChordFeedback("已彻底卸载外置和弦引擎，磁盘空间已释放。");
                _vm.RefreshChordEngineState(reloadCurrentTrack: true);
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                ShowChordFeedback($"卸载失败：{ex.Message}");
            }
        }
        finally
        {
            if (!_closed)
            {
                SetChordEngineBusy(false);
                RefreshChordEngineStatusAsync();
            }
        }
    }

    private void SetChordEngineBusy(bool busy)
    {
        _isChordEngineBusy = busy;
        ChordInstallButton.Content = busy ? "取消安装" : "一键安装引擎与模型";
        ChordVerifyButton.IsEnabled = !busy;
        ChordUninstallButton.IsEnabled = !busy;
        ChordMirrorPresetBox.IsEnabled = !busy;
        ChordCustomMirrorsPanel.IsEnabled = !busy;
    }

    private void ShowChordFeedback(string message)
    {
        ChordEngineFeedbackText.Text = message;
        ChordEngineFeedbackText.Visibility = Visibility.Visible;
    }

    private void CancelChordEngineInstallOnClose()
    {
        try
        {
            _chordInstallCts?.Cancel();
        }
        catch
        {
            // Ignore close cancel race.
        }
    }
}
