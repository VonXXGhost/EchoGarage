using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using EchoGarage.App.ViewModels;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Conversion;

namespace EchoGarage.App.Views;

public partial class SettingsWindow
{
    private bool _loadingCache;
    private bool _applyingCache;

    private string vm_LibrarySummary() => _vm.LibrarySummary;

    private void RefreshFolders()
    {
        FolderList.ItemsSource = _vm.Sources
            .Where(s => s.Kind == SourceKind.Folder && s.Folder is not null)
            .ToList();
    }

    private void OnRefreshDevices(object sender, RoutedEventArgs e) => _vm.RefreshDevices();

    private void UpdateAssociationStatus()
    {
        var state = _host.Associations.GetRegistrationState();
        var count = state.Count(s => s.Registered || s.OpenWithRegistered);
        AssociationStatusText.Text = count > 0
            ? $"已注册为 {count} 种音频格式的候选打开方式（可在上方按钮中调整格式或取消注册）。"
            : _host.Associations.IsRegistered()
                ? "检测到残留的注册条目，但未登记任何格式，建议重新打开“文件关联”完成注册。"
                : "尚未注册。注册是可选手动操作，启动时不会自动注册。";
    }

    private void PopulateEncoders()
    {
        NeroAacPathBox.Text = _host.Settings.Current.Encoders.NeroAacPath;
        UpdateEncoderStatus();
    }

    private void UpdateEncoderStatus()
    {
        var locator = new EncoderLocator(AppContext.BaseDirectory);
        var flac = locator.Locate(ConversionTool.Flac, null);
        var lame = locator.Locate(ConversionTool.Lame, null);
        var ssrc = locator.Locate(ConversionTool.Ssrc, null);
        static string State(string? path) => path is null ? "未找到" : "已就绪";
        EncoderStatusText.Text = $"内置编码器状态：FLAC {State(flac)} · LAME {State(lame)} · SSRC {State(ssrc)}。";
    }

    private void OnBrowseNeroAac(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 neroAacEnc.exe",
            Filter = "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        var current = NeroAacPathBox.Text.Trim();
        if (File.Exists(current))
        {
            dialog.FileName = current;
        }

        if (dialog.ShowDialog(this) == true)
        {
            NeroAacPathBox.Text = dialog.FileName;
            SaveNeroAacPath();
        }
    }

    private void OnNeroAacPathLostFocus(object sender, RoutedEventArgs e) => SaveNeroAacPath();

    private void SaveNeroAacPath()
    {
        var path = NeroAacPathBox.Text.Trim();
        if (string.Equals(_host.Settings.Current.Encoders.NeroAacPath, path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _host.Settings.Current.Encoders.NeroAacPath = path;
        SaveSettings();
    }

    /// <summary>响度调整窗口的默认目标响度（-60.0 … 0.0 LUFS，默认 -10.0）。</summary>
    private void PopulateLoudnessSettings()
    {
        LoudnessTargetBox.Text = _host.Settings.Current.LoudnessDefaultTargetLufs.ToString("0.0", CultureInfo.InvariantCulture);
    }

    private void OnLoudnessTargetLostFocus(object sender, RoutedEventArgs e) => SaveLoudnessTarget();

    private void SaveLoudnessTarget()
    {
        var current = _host.Settings.Current.LoudnessDefaultTargetLufs;
        var text = LoudnessTargetBox.Text.Trim();
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
            !double.IsFinite(value))
        {
            LoudnessTargetBox.Text = current.ToString("0.0", CultureInfo.InvariantCulture);
            return;
        }

        value = Math.Round(Math.Clamp(value, -60.0, 0.0), 1, MidpointRounding.AwayFromZero);
        LoudnessTargetBox.Text = value.ToString("0.0", CultureInfo.InvariantCulture);
        if (Math.Abs(value - current) < 0.0001)
        {
            return;
        }

        _host.Settings.Current.LoudnessDefaultTargetLufs = value;
        SaveSettings();
    }

    // =====================================================================
    // File operation destinations (ADR-021)
    // =====================================================================

    private void RefreshFileDestinationList()
    {
        FileDestinationList.ItemsSource = _host.Settings.Current.FileDestinations.ToList();
    }

    private void ApplyFileDestinations(IEnumerable<string> values, string status)
    {
        var normalized = FileDestinations.Normalize(values);
        _host.Settings.Current.FileDestinations = normalized;
        SaveSettings();
        RefreshFileDestinationList();
        FileDestinationStatusText.Text = status;
    }

    private void OnAddFileDestination(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择目标文件夹",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var values = _host.Settings.Current.FileDestinations.ToList();
        if (!FileDestinations.Add(values, dialog.FolderName))
        {
            FileDestinationStatusText.Text = values.Count >= FileDestinations.MaxCount
                ? $"最多只能记住 {FileDestinations.MaxCount} 个文件夹，请先移除不再需要的目录。"
                : "该文件夹已经在列表中。";
            return;
        }

        ApplyFileDestinations(values, $"已添加：{dialog.FolderName}");
    }

    private void OnRemoveFileDestination(object sender, RoutedEventArgs e)
    {
        if (FileDestinationList.SelectedItem is not string directory)
        {
            FileDestinationStatusText.Text = "请先在列表中选择要移除的文件夹。";
            return;
        }

        var values = _host.Settings.Current.FileDestinations.ToList();
        FileDestinations.Remove(values, directory);
        ApplyFileDestinations(values, $"已移除：{directory}");
    }

    private void OnMoveFileDestinationUp(object sender, RoutedEventArgs e) => MoveFileDestination(-1);

    private void OnMoveFileDestinationDown(object sender, RoutedEventArgs e) => MoveFileDestination(1);

    private void MoveFileDestination(int offset)
    {
        if (FileDestinationList.SelectedItem is not string directory)
        {
            return;
        }

        var values = _host.Settings.Current.FileDestinations.ToList();
        var index = values.FindIndex(item => string.Equals(item, directory, StringComparison.OrdinalIgnoreCase));
        var target = index + offset;
        if (index < 0 || target < 0 || target >= values.Count)
        {
            return;
        }

        (values[index], values[target]) = (values[target], values[index]);
        ApplyFileDestinations(values, "顺序已更新，右键菜单会按新顺序显示。");
        FileDestinationList.SelectedItem = directory;
    }

    // =====================================================================
    // Cache & folders
    // =====================================================================

    private void OnBrowseCache(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择缓存目录",
            InitialDirectory = Directory.Exists(CacheDirBox.Text) ? CacheDirBox.Text : _host.Paths.DefaultCacheDirectory
        };
        if (dialog.ShowDialog(this) == true)
        {
            CacheDirBox.Text = dialog.FolderName;
        }
    }

    private async void OnApplyCache(object sender, RoutedEventArgs e)
    {
        if (_applyingCache || _closed)
        {
            return;
        }

        var directory = CacheDirBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        _applyingCache = true;
        ApplyCacheButton.IsEnabled = false;
        CacheStatusText.Text = "正在更新缓存目录…";
        try
        {
            await _host.ApplyCacheDirectoryAsync(directory, _windowCts.Token);
            if (_closed)
            {
                return;
            }

            CacheDirBox.Text = _host.Settings.Current.CacheDirectory;
            CacheStatusText.Text = "缓存目录已更新，封面缓存已迁移。";
            _vm.SetStatus("缓存目录已更新");
        }
        catch (OperationCanceledException)
        {
            // Window closed while applying cache directory.
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                CacheStatusText.Text = $"应用失败：{ex.Message}";
            }
        }
        finally
        {
            _applyingCache = false;
            if (!_closed)
            {
                ApplyCacheButton.IsEnabled = true;
            }
        }
    }

    private async void OnClearCoverCache(object sender, RoutedEventArgs e)
    {
        await ClearCacheSafeAsync(
            cover: true,
            waveform: false,
            bpm: false,
            chords: false,
            prompt: "清空封面缓存",
            detail: "删除后滚动列表时会重新解码并写入新的封面缓存。",
            done: "封面缓存已清空，滚动列表时会重新生成。");
    }

    private async void OnClearWaveformCache(object sender, RoutedEventArgs e)
    {
        await ClearCacheSafeAsync(
            cover: false,
            waveform: true,
            bpm: false,
            chords: false,
            prompt: "清空波形缓存",
            detail: "删除后再次播放歌曲时会重新分析波形（每首约 0.3–1 秒后台任务）。",
            done: "波形缓存已清空，重新播放时会重新分析。");
    }

    private async void OnClearBpmCache(object sender, RoutedEventArgs e)
    {
        await ClearCacheSafeAsync(
            cover: false,
            waveform: false,
            bpm: true,
            chords: false,
            prompt: "清空 BPM 测量缓存",
            detail: "仅删除算法自动测量的 BPM 缓存，你手动修正过的 BPM 记录会完整保留。",
            done: "BPM 测量缓存已清空（手动修正记录已保留）。");
    }

    private async void OnClearChordCache(object sender, RoutedEventArgs e)
    {
        await ClearCacheSafeAsync(
            cover: false,
            waveform: false,
            bpm: false,
            chords: true,
            prompt: "清空和弦分析缓存",
            detail: "仅删除自动分析生成的和弦与调性缓存，你手动校准过的主调记录会完整保留。",
            done: "和弦分析缓存已清空（手动调性校准已保留）。");
    }

    private async void OnClearAllCaches(object sender, RoutedEventArgs e)
    {
        await ClearCacheSafeAsync(
            cover: true,
            waveform: true,
            bpm: true,
            chords: true,
            prompt: "清空全部缓存",
            detail: "封面、波形、BPM 与和弦自动分析缓存都会被清空；手动修正过的 BPM、手动调性校准、外置引擎本体、媒体库与设置不受影响。",
            done: "封面、波形、BPM 与和弦分析缓存已清空。");
    }

    private async Task ClearCacheSafeAsync(bool cover, bool waveform, bool bpm, bool chords, string prompt, string detail, string done)
    {
        try
        {
            await ClearCacheAsync(cover, waveform, bpm, chords, prompt, detail, done);
        }
        catch (Exception ex)
        {
            CacheStatusText.Text = $"清理失败：{ex.Message}";
            _host.Logger.Error($"Clear cache ({prompt}) failed", ex);
        }
    }

    private async Task ClearCacheAsync(bool cover, bool waveform, bool bpm, bool chords, string prompt, string detail, string done)
    {
        if ((cover || waveform) && !EnsureCacheDirectoryApplied())
        {
            return;
        }

        var cacheDirectory = _vm.Settings.CacheDirectory;
        var (coverFiles, waveformFiles) = await Task.Run(() => CountCacheFiles(cacheDirectory));
        if (_closed)
        {
            return;
        }

        var bpmStats = bpm ? await _host.Bpm.GetCacheStatsAsync() : new BpmCacheStats(0, 0, 0);
        var chordStats = chords ? await _host.Chords.GetCacheStatsAsync() : new ChordCacheStats(0, 0, 0);
        if (_closed)
        {
            return;
        }
        var summaryParts = new List<string>();
        if (cover || waveform)
        {
            var fileCount = (cover ? coverFiles : 0) + (waveform ? waveformFiles : 0);
            summaryParts.Add($"{fileCount} 个文件");
        }

        if (bpm)
        {
            summaryParts.Add($"{bpmStats.MeasuredCount} 条 BPM 测量记录");
        }

        if (chords)
        {
            summaryParts.Add($"{chordStats.AnalyzedCount} 首和弦分析记录");
        }

        var countText = string.Join("，", summaryParts);
        if (ThemedMessageWindow.Show(this, $"{prompt}（{countText}）？\n\n{detail}", "EchoGarage",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
        {
            return;
        }

        try
        {
            if (cover)
            {
                await _host.Covers!.ClearAsync();
                _host.CoverImages.ClearMemoryCache();
            }

            if (waveform)
            {
                await _host.WaveformCache.ClearAsync();
                // 正在播放的曲目立即重算，避免进度区空白到下次切歌。
                _vm.StartWaveformLoad(_vm.CurrentRow?.Track.Path);
            }

            if (bpm)
            {
                await _host.Bpm.ClearMeasuredCacheAsync();
                _vm.RefreshNowPlayingBpmDisplay(reloadFromStore: true);
            }

            if (chords)
            {
                await _host.Chords.ClearAnalysisCacheAsync();
                _vm.RefreshChordEngineState(reloadCurrentTrack: true);
            }

            CacheStatusText.Text = done;
            _vm.SetStatus(done);
        }
        catch (Exception ex)
        {
            CacheStatusText.Text = $"清理失败：{ex.Message}";
            _host.Logger.Error($"Clear cache ({prompt}) failed", ex);
        }
    }

    private bool EnsureCacheDirectoryApplied()
    {
        if (_vm.Settings.CacheDirectory.Equals(CacheDirBox.Text.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        CacheStatusText.Text = "请先点击“应用目录”再清理。";
        return false;
    }

    private void OnClearCacheMenuClick(object sender, RoutedEventArgs e)
    {
        if (ClearCacheButton.ContextMenu is { } menu)
        {
            menu.PlacementTarget = ClearCacheButton;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    private async void OnClearCacheMenuOpened(object sender, RoutedEventArgs e)
    {
        try
        {
            // 只在菜单真正打开时后台枚举目录与查询统计，避免阻塞 UI 线程。
            var cacheDirectory = _vm.Settings.CacheDirectory;
            var (coverFiles, waveformFiles) = await Task.Run(() => CountCacheFiles(cacheDirectory));
            if (_closed || !ClearCacheMenu.IsOpen)
            {
                return;
            }

            var bpmMeasured = 0;
            try
            {
                var stats = await _host.Bpm.GetCacheStatsAsync();
                bpmMeasured = stats.MeasuredCount;
            }
            catch (Exception ex)
            {
                _host.Logger.Debug($"BPM cache count failed: {ex.Message}");
            }

            var chordAnalyzed = 0;
            try
            {
                var chordStats = await _host.Chords.GetCacheStatsAsync();
                chordAnalyzed = chordStats.AnalyzedCount;
            }
            catch (Exception ex)
            {
                _host.Logger.Debug($"Chord cache count failed: {ex.Message}");
            }

            if (_closed || !ClearCacheMenu.IsOpen)
            {
                return;
            }

            ClearCoverCacheItem.Header = $"清空封面缓存（{coverFiles} 个文件）";
            ClearWaveformCacheItem.Header = $"清空波形缓存（{waveformFiles} 个文件）";
            ClearBpmCacheItem.Header = $"清空 BPM 测量缓存（{bpmMeasured} 条记录）";
            ClearChordCacheItem.Header = $"清空和弦分析缓存（{chordAnalyzed} 首）";
            ClearAllCachesItem.Header = $"清空全部缓存（{coverFiles + waveformFiles} 个文件，{bpmMeasured} 条 BPM，{chordAnalyzed} 首和弦）";
        }
        catch (Exception ex)
        {
            _host.Logger.Debug($"Refreshing clear-cache menu failed: {ex.Message}");
        }
    }

    private (int Covers, int Waveforms) CountCacheFiles(string directory)
    {
        var covers = 0;
        var waveforms = 0;
        try
        {
            if (Directory.Exists(directory))
            {
                covers = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly).Count();
            }

            var waveformDirectory = Path.Combine(directory, "Waveforms");
            if (Directory.Exists(waveformDirectory))
            {
                waveforms = Directory.EnumerateFiles(waveformDirectory, "*.wfm", SearchOption.TopDirectoryOnly).Count();
            }
        }
        catch (Exception ex)
        {
            _host.Logger.Debug($"Cache file count failed: {ex.Message}");
        }

        return (covers, waveforms);
    }

    private void OnOpenCache(object sender, RoutedEventArgs e) => OpenFolder(CacheDirBox.Text);

    private void OnWaveformLimitChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingCache || WaveformLimitBox.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            !int.TryParse(tag, out var megabytes))
        {
            return;
        }

        _host.Settings.Current.WaveformCacheLimitMb = megabytes;
        SaveSettings();
        // 立刻按新上限收缩一次，用户不用等下次保存波形才发现磁盘没变小。
        _host.TrimWaveformCache();
        CacheStatusText.Text = megabytes <= 0
            ? "波形缓存上限：不限制。"
            : $"波形缓存上限：{megabytes} MB，超出后自动删除最久未使用的波形。";
    }

    private void OnCoverLimitChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingCache || CoverLimitBox.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            !int.TryParse(tag, out var megabytes))
        {
            return;
        }

        _host.Settings.Current.CoverCacheLimitMb = megabytes;
        SaveSettings();
        // 立刻按新上限收缩一次，用户不用等下次听歌才发现磁盘没变小。
        _host.TrimCoverCache();
        CacheStatusText.Text = megabytes <= 0
            ? "封面缓存上限：不限制。"
            : $"封面缓存上限：{megabytes} MB，超出后自动删除最久未使用的封面。";
    }

    private void OnChordLimitChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingCache || ChordLimitBox.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            !int.TryParse(tag, out var maxEntries))
        {
            return;
        }

        _host.Settings.Current.ChordCacheLimitCount = maxEntries;
        SaveSettings();
        _host.TrimChordCache();
        CacheStatusText.Text = maxEntries <= 0
            ? "和弦缓存上限：不限制。"
            : $"和弦缓存上限：{maxEntries} 首，超出后自动淘汰最久未使用的和弦缓存（保留手动调性校准）。";
    }

    private static int ChordCacheLimitToIndex(int maxEntries) => maxEntries switch
    {
        <= 0 => 5,
        <= 200 => 0,
        <= 500 => 1,
        <= 1000 => 2,
        <= 2000 => 3,
        _ => 4
    };

    private static int CoverCacheLimitToIndex(int megabytes) => megabytes switch
    {
        <= 0 => 5,
        <= 256 => 0,
        <= 512 => 1,
        <= 1024 => 2,
        <= 2048 => 3,
        _ => 4
    };

    private static int CacheLimitToIndex(int megabytes) => megabytes switch
    {
        <= 0 => 4,
        <= 128 => 0,
        <= 256 => 1,
        <= 512 => 2,
        _ => 3
    };

    private void OnOpenLogs(object sender, RoutedEventArgs e) => OpenFolder(_host.Paths.LogsDirectory);

    private void OnOpenConfig(object sender, RoutedEventArgs e) => OpenFolder(_host.Paths.ConfigDirectory);

    private void OnOpenData(object sender, RoutedEventArgs e) => OpenFolder(_host.Paths.DataDirectory);

    private static void OpenFolder(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", path)
                {
                    UseShellExecute = true
                });
            }
        }
        catch
        {
            // Ignore.
        }
    }

    private async void OnRemoveFolder(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SourceNodeViewModel node } || node.Folder is null)
        {
            return;
        }

        if (ThemedMessageWindow.Show(this, $"从媒体库移除文件夹“{node.Name}”？\n不会删除磁盘上的任何文件。", "EchoGarage",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
        {
            return;
        }

        try
        {
            await _host.LibraryRepository.RemoveFolderAsync(node.Folder.Id);
            _host.Watcher.Stop();
            _host.Watcher.Start(await _host.LibraryRepository.GetFoldersAsync());
            await _vm.ReloadSourcesPublicAsync();
            await _vm.SelectSourceAsync(_vm.Sources.FirstOrDefault());
            RefreshFolders();
            LibrarySummaryText.Text = _vm.LibrarySummary;
        }
        catch (Exception ex)
        {
            _host.Logger.Error($"Removing library folder failed ({node.Folder.Path})", ex);
            _vm.SetStatus($"移除文件夹失败：{ex.Message}");
        }
    }

    private async void OnRescan(object sender, RoutedEventArgs e)
    {
        try
        {
            await _vm.RescanCommand.ExecuteAsync(null);
            LibrarySummaryText.Text = _vm.LibrarySummary;
            RefreshFolders();
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Rescanning library from settings failed", ex);
            _vm.SetStatus($"重新扫描失败：{ex.Message}");
        }
    }

    private void OnManageAssociations(object sender, RoutedEventArgs e)
    {
        var window = new FileAssociationWindow(_host) { Owner = this };
        window.ShowDialog();
        UpdateAssociationStatus();
    }

    private void OnToggleAutoScan(object sender, RoutedEventArgs e)
    {
        _host.Settings.Current.AutoScanOnStartup = AutoScanCheck.IsChecked == true;
        SaveSettings();
    }

    private void OnToggleRestoreLast(object sender, RoutedEventArgs e)
    {
        _host.Settings.Current.RestoreLastPlaylist = RestoreLastCheck.IsChecked == true;
        SaveSettings();
    }
}
