using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using EchoGarage.App.ViewModels;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App.Views;

public partial class SettingsWindow : ThemedWindow
{
    private readonly AppHost _host;
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _saveDebounceTimer;
    private readonly DispatcherTimer _playbackStatsTimer;
    private readonly CancellationTokenSource _windowCts = new();
    private bool _pendingDebouncedSave;
    private bool _refreshingPlaybackStats;
    private bool _closed;

    public SettingsWindow(AppHost host, MainViewModel vm)
    {
        _host = host;
        _vm = vm;
        InitializeComponent();
        DataContext = vm;
        _saveDebounceTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(400),
            DispatcherPriority.Background,
            OnSaveDebounceTick,
            Dispatcher);
        _saveDebounceTimer.Stop();
        _playbackStatsTimer = new DispatcherTimer(
            TimeSpan.FromSeconds(1),
            DispatcherPriority.Background,
            OnPlaybackStatsTimerTick,
            Dispatcher);
        _playbackStatsTimer.Stop();
        Populate();
    }

    private void Populate()
    {
        var settings = _host.Settings.Current;
        AutoScanCheck.IsChecked = settings.AutoScanOnStartup;
        RestoreLastCheck.IsChecked = settings.RestoreLastPlaylist;
        CacheDirBox.Text = settings.CacheDirectory;
        _loadingCache = true;
        WaveformLimitBox.SelectedIndex = CacheLimitToIndex(settings.WaveformCacheLimitMb);
        CoverLimitBox.SelectedIndex = CoverCacheLimitToIndex(settings.CoverCacheLimitMb);
        ChordLimitBox.SelectedIndex = ChordCacheLimitToIndex(settings.ChordCacheLimitCount);
        _loadingCache = false;
        RefreshFileDestinationList();
        LibrarySummaryText.Text = vm_LibrarySummary();
        AppVersionText.Text = FormatAssemblyVersion();
        StartupText.Text = $"启动耗时：{App.Timeline.ElapsedAt("window-shown").TotalMilliseconds:F0} ms（窗口显示） · " +
                           $"日志：{_host.Paths.LogsDirectory}";
        DataDirText.Text = $"数据库：{_host.Paths.DatabaseFile}";
        DataPathText.Text = $"配置目录：{_host.Paths.ConfigDirectory}\n" +
                            $"数据目录：{_host.Paths.DataDirectory}";
        RecordPlaybackStatsCheck.IsChecked = settings.RecordPlaybackDurationStats;
        _ = RefreshPlaybackStatsAsync();
        RefreshFolders();
        PopulateHotkeys();
        PopulateEncoders();
        PopulateLoudnessSettings();
        PopulateBpmSettings();
        UpdateAssociationStatus();
        PopulateWebTagSettings();
        PopulateVisualizer();
        PopulateChordSettings();
        PopulateGenreDictionary();
        PopulateTagNormalizationRules();
        SelectDefaultSettingsPage();
    }

    private static string FormatAssemblyVersion()
    {
        var assembly = typeof(SettingsWindow).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plusIndex = informational.IndexOf('+');
            var clean = plusIndex >= 0 ? informational[..plusIndex] : informational;
            if (!string.IsNullOrWhiteSpace(clean))
            {
                return $"EchoGarage v{clean}";
            }
        }

        var version = assembly.GetName().Version?.ToString(3) ?? "1.1.0";
        return $"EchoGarage v{version}";
    }

    /// <summary>诊断截图用：按导航 Tag 选中设置页（Appearance/Playback/Hotkeys/Library/Files/About）。</summary>
    public void SelectPage(string tag)
    {
        foreach (var item in SettingsNav.Items)
        {
            if (item is ListBoxItem { Tag: string itemTag } &&
                string.Equals(itemTag, tag, StringComparison.Ordinal))
            {
                SettingsNav.SelectedItem = item;
                return;
            }
        }
    }

    /// <summary>默认选中左侧导航的第一项（外观）。</summary>
    private void SelectDefaultSettingsPage()
    {
        if (SettingsNav.SelectedIndex < 0)
        {
            SettingsNav.SelectedIndex = 0;
        }
    }

    /// <summary>根据左侧导航的选中项切换右侧页面可见性。</summary>
    private void OnSettingsNavChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PageAppearance is null)
        {
            // InitializeComponent 期间可能先触发一次，此时页面字段还没就绪。
            return;
        }

        if (SettingsSearchBox is not null && !string.IsNullOrEmpty(SettingsSearchBox.Text))
        {
            SettingsSearchBox.Clear();
            return;
        }

        ApplySelectedNavPage();
    }

    private void ApplySelectedNavPage()
    {
        var tag = (SettingsNav.SelectedItem as ListBoxItem)?.Tag as string ?? "Appearance";
        PageAppearance.Visibility = tag == "Appearance" ? Visibility.Visible : Visibility.Collapsed;
        PagePlayback.Visibility = tag == "Playback" ? Visibility.Visible : Visibility.Collapsed;
        PageHotkeys.Visibility = tag == "Hotkeys" ? Visibility.Visible : Visibility.Collapsed;
        PageLibrary.Visibility = tag == "Library" ? Visibility.Visible : Visibility.Collapsed;
        PageFiles.Visibility = tag == "Files" ? Visibility.Visible : Visibility.Collapsed;
        PageAbout.Visibility = tag == "About" ? Visibility.Visible : Visibility.Collapsed;
        UpdatePlaybackStatsTimerState();
        if (PageAbout.Visibility == Visibility.Visible)
        {
            _ = RefreshPlaybackStatsAsync();
        }

        SettingsPageScroll?.ScrollToTop();
    }

    private StackPanel[] AllSettingPages =>
    [
        PageAppearance,
        PagePlayback,
        PageHotkeys,
        PageLibrary,
        PageFiles,
        PageAbout
    ];

    private void OnSettingsSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (PageAppearance is null || SettingsSearchPlaceholder is null || ClearSettingsSearchButton is null)
        {
            return;
        }

        var query = SettingsSearchBox.Text ?? string.Empty;
        var hasText = query.Length > 0;
        SettingsSearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        ClearSettingsSearchButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;

        ApplySettingsSearchFilter(query);
    }

    private void OnClearSettingsSearchClick(object sender, RoutedEventArgs e)
    {
        SettingsSearchBox.Clear();
        SettingsSearchBox.Focus();
    }

    private void ApplySettingsSearchFilter(string query)
    {
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length == 0)
        {
            RestoreAllSettingsSections();
            NoSettingsMatchText.Visibility = Visibility.Collapsed;
            ApplySelectedNavPage();
            return;
        }

        var totalMatchedGroups = 0;
        var isFirstVisiblePage = true;
        foreach (var page in AllSettingPages)
        {
            var pageMatchedGroups = 0;
            foreach (var group in GroupSectionPairs(page))
            {
                var corpus = CollectSectionCorpus(group);
                var matched = terms.All(term => corpus.Contains(term, StringComparison.OrdinalIgnoreCase));
                var visibility = matched ? Visibility.Visible : Visibility.Collapsed;
                foreach (var element in group)
                {
                    element.Visibility = visibility;
                }

                if (matched)
                {
                    pageMatchedGroups++;
                }
            }

            if (pageMatchedGroups > 0)
            {
                page.Visibility = Visibility.Visible;
                page.Margin = isFirstVisiblePage ? new Thickness(0) : new Thickness(0, 14, 0, 0);
                isFirstVisiblePage = false;
                totalMatchedGroups += pageMatchedGroups;
            }
            else
            {
                page.Visibility = Visibility.Collapsed;
                page.Margin = new Thickness(0);
            }
        }

        NoSettingsMatchText.Visibility = totalMatchedGroups == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdatePlaybackStatsTimerState();
        if (PageAbout.Visibility == Visibility.Visible)
        {
            _ = RefreshPlaybackStatsAsync();
        }

        SettingsPageScroll?.ScrollToTop();
    }

    private void RestoreAllSettingsSections()
    {
        foreach (var page in AllSettingPages)
        {
            page.Margin = new Thickness(0);
            foreach (UIElement child in page.Children)
            {
                child.Visibility = Visibility.Visible;
            }
        }
    }

    private static List<List<UIElement>> GroupSectionPairs(StackPanel page)
    {
        var groups = new List<List<UIElement>>();
        var current = new List<UIElement>();
        foreach (UIElement child in page.Children)
        {
            current.Add(child);
            if (child is Border)
            {
                groups.Add(current);
                current = [];
            }
        }

        if (current.Count > 0)
        {
            groups.Add(current);
        }

        return groups;
    }

    private static string CollectSectionCorpus(IEnumerable<UIElement> elements)
    {
        var texts = new List<string>();
        var visited = new HashSet<object>();
        foreach (var element in elements)
        {
            CollectDescendantText(element, texts, visited);
        }

        return string.Join(' ', texts);
    }

    private static void CollectDescendantText(object node, List<string> sink, HashSet<object> visited)
    {
        if (!visited.Add(node))
        {
            return;
        }

        switch (node)
        {
            case TextBlock tb when !string.IsNullOrWhiteSpace(tb.Text):
                sink.Add(tb.Text);
                break;
            case CheckBox cb when cb.Content is string s && !string.IsNullOrWhiteSpace(s):
                sink.Add(s);
                break;
            case RadioButton rb when rb.Content is string s && !string.IsNullOrWhiteSpace(s):
                sink.Add(s);
                break;
            case Button btn when btn.Content is string s && !string.IsNullOrWhiteSpace(s):
                sink.Add(s);
                break;
            case ComboBoxItem cbi when cbi.Content is string s && !string.IsNullOrWhiteSpace(s):
                sink.Add(s);
                break;
            case MenuItem mi when mi.Header is string s && !string.IsNullOrWhiteSpace(s):
                sink.Add(s);
                break;
        }

        if (node is DependencyObject depObj)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(depObj))
            {
                if (child is not null)
                {
                    CollectDescendantText(child, sink, visited);
                }
            }

            if (depObj is Visual)
            {
                var count = VisualTreeHelper.GetChildrenCount(depObj);
                for (var i = 0; i < count; i++)
                {
                    var visualChild = VisualTreeHelper.GetChild(depObj, i);
                    CollectDescendantText(visualChild, sink, visited);
                }
            }
        }
    }

    private void OnToggleRecordPlaybackStats(object sender, RoutedEventArgs e)
    {
        var enabled = RecordPlaybackStatsCheck.IsChecked == true;
        _host.Settings.Current.RecordPlaybackDurationStats = enabled;
        _host.PlaybackStats.IsEnabled = enabled;
        SaveSettings();
        UpdatePlaybackStatsTimerState();
        _ = RefreshPlaybackStatsAsync();
    }

    private void UpdatePlaybackStatsTimerState()
    {
        if (_closed || PageAbout is null)
        {
            _playbackStatsTimer.Stop();
            return;
        }

        if (PageAbout.Visibility == Visibility.Visible &&
            _host.PlaybackStats.IsEnabled &&
            !_host.PlaybackStats.IsSuppressed)
        {
            if (!_playbackStatsTimer.IsEnabled)
            {
                _playbackStatsTimer.Start();
            }
        }
        else
        {
            _playbackStatsTimer.Stop();
        }
    }

    private void OnPlaybackStatsTimerTick(object? sender, EventArgs e)
    {
        if (_closed || PageAbout.Visibility != Visibility.Visible)
        {
            _playbackStatsTimer.Stop();
            return;
        }

        if (_host.Player.State == AudioPlaybackState.Playing)
        {
            _ = RefreshPlaybackStatsAsync();
        }
    }

    private async Task RefreshPlaybackStatsAsync()
    {
        if (_closed || _refreshingPlaybackStats)
        {
            return;
        }

        _refreshingPlaybackStats = true;
        try
        {
            var summary = await _host.PlaybackStats.GetSummaryAsync(_windowCts.Token);
            if (_closed)
            {
                return;
            }

            TotalPlaybackDurationText.Text = PlaybackDurationLedger.FormatTotalDuration(summary.TotalDurationMs);
            PlaybackDurationDetailText.Text = FormatPlaybackDurationDetail(summary);
        }
        catch (OperationCanceledException)
        {
            // Window closed while loading stats.
        }
        catch (Exception ex)
        {
            _host.Logger.Warn($"Loading playback duration summary failed: {ex.Message}");
            if (!_closed)
            {
                TotalPlaybackDurationText.Text = "读取失败";
                PlaybackDurationDetailText.Text = "无法读取统计文件，详情请查看日志。";
            }
        }
        finally
        {
            _refreshingPlaybackStats = false;
        }
    }

    private static string FormatPlaybackDurationDetail(PlaybackDurationSummary summary)
    {
        if (summary.ActiveDays <= 0)
        {
            if (summary.IsSuppressed)
            {
                return "当前为诊断启动模式，本次会话不记录播放时长。";
            }

            return summary.IsTrackingEnabled
                ? "尚无播放记录，播放音频时将按本地自然日自动累计。"
                : "已暂停记录；勾选下方选项后将按本地自然日自动累计。";
        }

        var firstDate = summary.FirstRecordedDate?.ToString(PlaybackDurationLedger.DateKeyFormat, CultureInfo.InvariantCulture) ?? string.Empty;
        var detail = $"今日 {PlaybackDurationLedger.FormatTotalDuration(summary.TodayDurationMs)} · " +
                     $"已记录 {summary.ActiveDays} 天（自 {firstDate} 起）";
        if (summary.IsSuppressed)
        {
            detail += " · 诊断模式暂停记录";
        }
        else if (!summary.IsTrackingEnabled)
        {
            detail += " · 已暂停记录";
        }

        return detail;
    }

    private void OnCopyDataPathsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(DataPathText.Text ?? string.Empty);
            _vm.SetStatus("已复制配置与数据目录路径");
        }
        catch (Exception ex)
        {
            _host.Logger.Warn($"Copying data paths failed: {ex.Message}");
            _vm.SetStatus($"复制路径失败：{ex.Message}");
        }
    }

    private void SaveSettings()
    {
        _saveDebounceTimer.Stop();
        _pendingDebouncedSave = false;
        _ = SaveSettingsCoreAsync();
    }

    private void QueueSettingsSave()
    {
        _pendingDebouncedSave = true;
        _saveDebounceTimer.Stop();
        _saveDebounceTimer.Start();
    }

    private void OnSaveDebounceTick(object? sender, EventArgs e)
    {
        _saveDebounceTimer.Stop();
        if (!_pendingDebouncedSave)
        {
            return;
        }

        _pendingDebouncedSave = false;
        _ = SaveSettingsCoreAsync();
    }

    private async Task SaveSettingsCoreAsync()
    {
        try
        {
            await _host.Settings.SaveAsync();
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Saving settings failed", ex);
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        SaveNeroAacPath();
        SaveLoudnessTarget();
        _playbackStatsTimer.Stop();
        _saveDebounceTimer.Stop();
        if (_pendingDebouncedSave)
        {
            _pendingDebouncedSave = false;
            _ = SaveSettingsCoreAsync();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        CancelChordEngineInstallOnClose();
        _playbackStatsTimer.Stop();
        _windowCts.Cancel();
        _windowCts.Dispose();
        base.OnClosed(e);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (!string.IsNullOrEmpty(SettingsSearchBox.Text))
            {
                SettingsSearchBox.Clear();
                e.Handled = true;
                return;
            }

            Close();
        }
    }
}
