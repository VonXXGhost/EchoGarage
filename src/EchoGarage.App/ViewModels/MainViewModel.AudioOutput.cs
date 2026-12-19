using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EchoGarage.App.Services;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App.ViewModels;

public sealed partial class MainViewModel
{
    private bool _suppressOutputApply;
    // 偏好输出设备缺失时只提示一次回退，避免每次刷新重复打扰。
    private bool _fallbackNoticeShown;
    private bool _suppressVolumeSave;
    private bool _suppressVolumeCeilingSave;
    /// <summary>当前音量记忆上下文（设备端点 ID + 模式，ADR-033）；变化时才从记忆加载显示音量。</summary>
    private string? _volumeContextKey;
    private bool _suppressThemeApply;
    private int _deviceRefreshVersion;

    public ObservableCollection<AudioDeviceInfo> Devices { get; }

    public IReadOnlyList<string> OutputModeOptions { get; } = ["共享模式", "独占模式"];
    public IReadOnlyList<string> ThemeOptions { get; } = ThemeCatalog.All.Select(theme => theme.DisplayName).ToArray();

    [ObservableProperty]
    private int _themeIndex;

    [RelayCommand]
    private void SetTheme(string? index)
    {
        if (int.TryParse(index, out var value))
        {
            ThemeIndex = value;
        }
    }

    partial void OnThemeIndexChanged(int value)
    {
        if (_suppressThemeApply)
        {
            return;
        }

        var theme = ThemeCatalog.ByIndex(value);
        Settings.Theme = theme.Kind;
        ThemeManager.Apply(theme.Kind);
        _host.Logger.Info($"Theme switched to {theme.Kind} ({theme.DisplayName})");
        QueueSettingsSave();
        SetStatus($"界面主题：{theme.DisplayName}");
    }

    [ObservableProperty]
    private double _volume = 75;

    [ObservableProperty]
    private bool _isMuted;

    public string VolumeText => $"{Math.Round(Volume)}%";

    public string MuteToolTip => IsMuted ? "取消静音" : "静音";

    /// <summary>
    /// 音量滑块的悬停提示：显示当前模式下 100% 对应的上限（ADR-033）。
    /// </summary>
    public string VolumeToolTip =>
        $"音量 {Math.Round(Volume)}% · {CurrentModeText}音量上限 {Math.Round(CurrentVolumeCeiling * 100)}%";

    /// <summary>共享模式的音量上限（百分比 5–100）：音量滑块的 100% 映射到此值。ADR-033。</summary>
    [ObservableProperty]
    private double _sharedVolumeCeiling = 100;

    /// <summary>独占模式的音量上限（百分比 5–100）：避免绕过系统音量后输出过高功率。ADR-033。</summary>
    [ObservableProperty]
    private double _exclusiveVolumeCeiling = 100;

    private OutputMode CurrentOutputMode => OutputModeIndex == 1 ? OutputMode.Exclusive : OutputMode.Shared;

    private string CurrentModeText => CurrentOutputMode == OutputMode.Exclusive ? "独占模式" : "共享模式";

    private double CurrentVolumeCeiling => OutputVolumeResolver.GetCeiling(Settings, CurrentOutputMode);

    [ObservableProperty]
    private AudioDeviceInfo? _selectedDevice;

    [ObservableProperty]
    private int _outputModeIndex;

    [ObservableProperty]
    private string _outputDescription = "未初始化";

    /// <summary>Raised after the user edited the hotkey table in the settings dialog.</summary>
    public event EventHandler? HotkeysChanged;

    /// <summary>Lets the settings dialog tell the window to re-register the hotkeys.</summary>
    public void NotifyHotkeysChanged() => HotkeysChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Raised when a conversion preset shortcut should start the converter.</summary>
    public event EventHandler<string>? ConversionPresetRequested;

    /// <summary>Called by the hotkey service when a conversion preset shortcut is pressed.</summary>
    public void RequestConversionPreset(string? presetId)
    {
        if (!string.IsNullOrWhiteSpace(presetId))
        {
            ConversionPresetRequested?.Invoke(this, presetId);
        }
    }

    /// <summary>
    /// Persists presets edited in the converter settings dialog, then lets the hotkey service
    /// pick up the new shortcuts. Encoder paths are edited in the general settings page and are
    /// deliberately left untouched here so saving presets cannot overwrite them.
    /// </summary>
    public void ApplyConversionSettings(IReadOnlyList<ConversionPreset> presets)
    {
        Settings.ConversionPresets = ConversionPresetFactory.NormalizeAll(presets, Settings.Hotkeys, _host.Logger);
        QueueSettingsSave();
        NotifyHotkeysChanged();
        SetStatus("转换器设置已保存。");
    }

    // =====================================================================
    // 播放可视化（ADR-023）
    // =====================================================================

    /// <summary>右栏频谱可视化的数据源（由 AppHost 持有，生命周期与应用一致）。</summary>
    public ISpectrumSource Spectrum => _host.Spectrum;

    /// <summary>渲染层使用的不可变参数快照；设置变更时整体替换以触发视图重建。</summary>
    [ObservableProperty]
    private SpectrumOptions? _spectrumOptions;

    /// <summary>右栏是否显示可视化（设置里关掉时整块隐藏，把空间还给窗口）。</summary>
    public bool ShowVisualizer => Settings.Visualization.Kind != VisualizerKind.None;

    /// <summary>右栏可视化的渲染帧率上限（FPS，0 = 不限制；ADR-023（A1 修订），由设置页即时生效）。</summary>
    public int VisualizerFrameRateLimit => Settings.Visualization.FrameRateLimit.ToFps();

    /// <summary>
    /// 把设置里的可视化参数推给分析引擎，并刷新视图用的快照。
    /// 启动、设置窗改参数、导入配置后调用。
    /// </summary>
    public void RefreshVisualizer()
    {
        var visualization = Settings.Visualization;
        _host.Spectrum.Apply(visualization);
        SpectrumOptions = EchoGarage.Core.Models.SpectrumOptions.From(visualization.Spectrum);
        OnPropertyChanged(nameof(ShowVisualizer));
        OnPropertyChanged(nameof(VisualizerFrameRateLimit));
        OnPropertyChanged(nameof(EffectiveNowPlayingVisualizerKind));
        OnPropertyChanged(nameof(ShowNowPlayingVizCard));
        OnPropertyChanged(nameof(IsNowPlayingSpectrumVisible));
        OnPropertyChanged(nameof(IsNowPlayingChordsVisible));
        RefreshChordDisplayPreferences();
        RefreshNowPlayingChords();
    }

    partial void OnVolumeChanged(double value)
    {
        OnPropertyChanged(nameof(VolumeText));
        OnPropertyChanged(nameof(VolumeToolTip));

        if (_suppressVolumeSave)
        {
            return;
        }

        // 记住“当前设备 + 当前模式”的显示音量；实际增益还要乘模式上限（ADR-033）。
        OutputVolumeResolver.Remember(
            Settings, SelectedDevice?.Id, CurrentOutputMode, Math.Clamp(value / 100.0, 0, 1));
        ApplyEffectiveVolume();
        QueueSettingsSave();
    }

    partial void OnIsMutedChanged(bool value)
    {
        ApplyEffectiveVolume();
        OnPropertyChanged(nameof(VolumeText));
        OnPropertyChanged(nameof(MuteToolTip));
    }

    partial void OnSharedVolumeCeilingChanged(double value) =>
        OnVolumeCeilingChanged(OutputMode.Shared, value);

    partial void OnExclusiveVolumeCeilingChanged(double value) =>
        OnVolumeCeilingChanged(OutputMode.Exclusive, value);

    private void OnVolumeCeilingChanged(OutputMode mode, double value)
    {
        if (_suppressVolumeCeilingSave)
        {
            return;
        }

        Settings.VolumeCeilings ??= new OutputVolumeCeilings();
        var normalized = OutputVolumeResolver.ClampCeiling(value / 100.0);
        if (mode == OutputMode.Exclusive)
        {
            Settings.VolumeCeilings.Exclusive = normalized;
        }
        else
        {
            Settings.VolumeCeilings.Shared = normalized;
        }

        ApplyEffectiveVolume();
        OnPropertyChanged(nameof(VolumeToolTip));
        QueueSettingsSave();
        SetStatus($"{(mode == OutputMode.Exclusive ? "独占" : "共享")}模式音量上限已设为 " +
                  $"{Math.Round(normalized * 100)}%（音量滑块的 100% 对应此上限）");
    }

    /// <summary>初始化音量上限与显示音量（ADR-033）；只读设置，不触发保存。</summary>
    private void InitializeVolumeState()
    {
        SyncVolumeCeilingsFromSettings();
        // 启动时设备列表还没枚举：优先用“记住的偏好设备”查记忆；跟随默认设备时等首次刷新再切换上下文。
        _volumeContextKey = BuildVolumeContextKey(Settings.OutputDeviceId, Settings.OutputMode);
        SetDisplayVolume(OutputVolumeResolver.ResolveDisplayVolume(
            Settings, Settings.OutputDeviceId, Settings.OutputMode));
        ApplyEffectiveVolume();
    }

    /// <summary>把设置里的音量上限同步到设置页滑块（百分比）。</summary>
    private void SyncVolumeCeilingsFromSettings()
    {
        _suppressVolumeCeilingSave = true;
        try
        {
            SharedVolumeCeiling =
                OutputVolumeResolver.ClampCeiling(Settings.VolumeCeilings.Shared) * 100;
            ExclusiveVolumeCeiling =
                OutputVolumeResolver.ClampCeiling(Settings.VolumeCeilings.Exclusive) * 100;
        }
        finally
        {
            _suppressVolumeCeilingSave = false;
        }
    }

    /// <summary>
    /// 设备 / 模式切换后切换音量记忆上下文：只有上下文变化才从记忆重新加载显示音量，
    /// 避免同一设备的普通刷新把用户正在拖动的音量重置（ADR-033）。
    /// </summary>
    private void ApplyVolumeForContext(string? deviceId, OutputMode mode)
    {
        var key = BuildVolumeContextKey(deviceId, mode);
        if (string.Equals(key, _volumeContextKey, StringComparison.OrdinalIgnoreCase))
        {
            ApplyEffectiveVolume();
            return;
        }

        _volumeContextKey = key;
        var display = OutputVolumeResolver.ResolveDisplayVolume(Settings, deviceId, mode);
        SetDisplayVolume(display);
        ApplyEffectiveVolume();
        _host.Logger.Info(
            $"Output volume context switched: device={deviceId ?? "(default)"}, mode={mode}, " +
            $"display={Math.Round(display * 100)}%, ceiling={Math.Round(CurrentVolumeCeiling * 100)}%, " +
            $"gain={_host.Player.Volume:0.###}.");
    }

    private void SetDisplayVolume(double displayVolume)
    {
        _suppressVolumeSave = true;
        try
        {
            Volume = Math.Clamp(displayVolume, 0, 1) * 100;
        }
        finally
        {
            _suppressVolumeSave = false;
        }

        OnPropertyChanged(nameof(VolumeToolTip));
    }

    /// <summary>把对数曲线映射后的显示音量 × 当前模式上限写入播放器（静音时写 0）。</summary>
    private void ApplyEffectiveVolume()
    {
        var display = Math.Clamp(Volume / 100.0, 0, 1);
        var ceiling = CurrentVolumeCeiling;
        var gain = OutputVolumeResolver.GetEffectiveGain(display, ceiling);
        _host.Player.Volume = IsMuted ? 0 : gain;
        _host.Logger.Debug(
            $"Applied output volume: display={display:0.###} ceiling={ceiling:0.###} " +
            $"gain={gain:0.###} muted={IsMuted} mode={CurrentOutputMode}.");
    }

    private static string BuildVolumeContextKey(string? deviceId, OutputMode mode) =>
        $"{deviceId?.Trim() ?? "(default)"}|{mode}";

    [RelayCommand]
    private void ToggleMute() => IsMuted = !IsMuted;

    /// <summary>
    /// 按 UI 步进（5%）调整显示音量并解除静音；音量条滚轮与音量快捷键共用此逻辑。
    /// <paramref name="direction"/> 为正向上、为负向下。
    /// </summary>
    public void AdjustVolume(int direction)
    {
        if (direction == 0)
        {
            return;
        }

        IsMuted = false;
        Volume = OutputVolumeResolver.StepDisplayPercent(Volume, direction);
    }

    // =====================================================================
    // Audio output
    // =====================================================================

    public void RefreshDevices() => _ = RefreshDevicesAsync();

    private async Task RefreshDevicesAsync()
    {
        if (_isDisposed)
        {
            return;
        }

        var version = Interlocked.Increment(ref _deviceRefreshVersion);
        try
        {
            // 若后台设备监视器已产出快照则直接复用，避免启动阶段与监视器并发触发两次 2 秒 COM 枚举。
            var devices = _host.DeviceMonitor.CurrentSnapshot ?? await Task.Run(() => _host.Player.GetOutputDevices());
            if (_isDisposed || version != Volatile.Read(ref _deviceRefreshVersion))
            {
                return;
            }

            if (_dispatcher.CheckAccess())
            {
                ApplyOutputDevices(devices, changes: null, announce: false);
            }
            else
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    if (!_isDisposed && version == Volatile.Read(ref _deviceRefreshVersion))
                    {
                        ApplyOutputDevices(devices, changes: null, announce: false);
                    }
                }, DispatcherPriority.Background);
            }
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Refreshing audio devices failed", ex);
        }
    }

    /// <summary>
    /// 设备监视器回调（可能来自 COM / 监视线程）：切回 UI 线程后刷新下拉框。
    /// 初始快照与打开窗口时的 <see cref="RefreshDevices"/> 重复，因此不播报。
    /// </summary>
    private void OnAudioDevicesChanged(object? sender, AudioDevicesChangedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        try
        {
            _dispatcher.BeginInvoke(
                new Action(() =>
                {
                    if (_isDisposed)
                    {
                        return;
                    }

                    Interlocked.Increment(ref _deviceRefreshVersion);
                    ApplyOutputDevices(e.Devices, e.Changes, announce: !e.IsInitialSnapshot);
                }),
                DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            _host.Logger.Debug($"Scheduling audio device refresh failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 用新的设备快照刷新下拉框并重新应用输出配置。
    /// <para>
    /// 记住的偏好设备（<see cref="AppSettings.OutputDeviceId"/>）缺失时回退到系统默认设备，
    /// 但**不覆盖**设置里的偏好 ID：设备重新出现后监视器会再次选中它。
    /// </para>
    /// </summary>
    private void ApplyOutputDevices(
        IReadOnlyList<AudioDeviceInfo> devices,
        AudioDeviceChangeSet? changes,
        bool announce)
    {
        var previousSelection = SelectedDevice;
        var selection = OutputDeviceSelector.Select(devices, Settings.OutputDeviceId);
        var mode = Settings.OutputMode;

        _suppressOutputApply = true;
        try
        {
            Devices.Clear();
            foreach (var device in devices)
            {
                Devices.Add(device);
            }

            SelectedDevice = selection.Device;
            OutputModeIndex = mode == OutputMode.Exclusive ? 1 : 0;
        }
        finally
        {
            _suppressOutputApply = false;
        }

        // 偏好设备不可用时下发 null = 跟随系统默认；否则按偏好 ID 精确匹配。
        _host.Player.ConfigureOutput(selection.IsPreferredAvailable ? Settings.OutputDeviceId : null, mode);
        OutputDescription = ComposeOutputDescription(selection);
        // 切换设备 / 模式后应用该设备在该模式下的音量记忆（ADR-033）。
        ApplyVolumeForContext(selection.Device?.Id, mode);
        if (selection.IsPreferredAvailable)
        {
            _fallbackNoticeShown = false;
        }

        if (announce)
        {
            AnnounceDeviceChanges(previousSelection, selection, changes ?? AudioDeviceChangeDetector.Compare([], devices));
        }
        else
        {
            _host.Logger.Info(
                $"Audio devices refreshed: {devices.Count} device(s), selected " +
                $"{(selection.Device?.FriendlyName ?? "(none)")}{(selection.IsFallback ? " (fallback to default)" : string.Empty)}.");
            if (selection.IsFallback)
            {
                ShowFallbackNotice(selection);
            }
        }
    }

    /// <summary>
    /// 偏好设备缺失时在状态栏提示一次回退结果（启动 / 手动刷新都可能触发）；
    /// 设备恢复或用户重新选择设备后会重置，下次丢失可再次提示。
    /// </summary>
    private void ShowFallbackNotice(OutputDeviceSelection selection)
    {
        if (_fallbackNoticeShown)
        {
            return;
        }

        _fallbackNoticeShown = true;
        SetStatus($"上次使用的输出设备不可用，已回退到默认设备：{selection.Device?.FriendlyName}");
    }

    private void AnnounceDeviceChanges(
        AudioDeviceInfo? previousSelection,
        OutputDeviceSelection selection,
        AudioDeviceChangeSet changes)
    {
        if (Devices.Count == 0)
        {
            SetStatus("未检测到可用的输出设备");
            return;
        }

        if (selection.IsFallback)
        {
            _fallbackNoticeShown = true;
            SetStatus($"上次使用的输出设备不可用，已回退到默认设备：{selection.Device?.FriendlyName}");
            return;
        }

        var restoredPreferred =
            selection.HasPreference &&
            selection.IsPreferredAvailable &&
            (changes.Added.Any(d => string.Equals(d.Id, selection.PreferredDeviceId, StringComparison.OrdinalIgnoreCase)) ||
             !string.Equals(previousSelection?.Id, selection.Device?.Id, StringComparison.OrdinalIgnoreCase));
        if (restoredPreferred)
        {
            SetStatus($"已恢复上次使用的输出设备：{selection.Device?.FriendlyName}");
            return;
        }

        if (changes.Removed.Count > 0)
        {
            SetStatus($"输出设备已断开：{string.Join("、", changes.Removed.Select(d => d.FriendlyName))}");
            return;
        }

        if (changes.DefaultChanged)
        {
            SetStatus($"默认输出设备已切换：{changes.CurrentDefault?.FriendlyName ?? "系统默认"}");
            return;
        }

        if (changes.Added.Count > 0)
        {
            SetStatus($"检测到新的输出设备：{string.Join("、", changes.Added.Select(d => d.FriendlyName))}");
            return;
        }

        if (changes.Renamed.Count > 0)
        {
            SetStatus($"输出设备已更新：{string.Join("、", changes.Renamed.Select(d => d.FriendlyName))}");
        }
    }

    private string ComposeOutputDescription(OutputDeviceSelection? selection = null)
    {
        selection ??= OutputDeviceSelector.Select(Devices, Settings.OutputDeviceId);
        var modeText = OutputModeIndex == 1 ? "独占模式" : "共享模式";
        if (selection.Device is null)
        {
            return $"未检测到输出设备 · {modeText}";
        }

        var text = $"{selection.Device.FriendlyName} · {modeText}";
        if (selection.IsFallback)
        {
            text += "（上次使用的输出设备不可用，已回退到系统默认）";
        }

        return text;
    }

    partial void OnSelectedDeviceChanged(AudioDeviceInfo? value)
    {
        if (_suppressOutputApply || value is null)
        {
            return;
        }

        ApplyOutput(deviceChanged: true);
    }

    partial void OnOutputModeIndexChanged(int value)
    {
        if (_suppressOutputApply)
        {
            return;
        }

        ApplyOutput(deviceChanged: false);
    }

    private void ApplyOutput(bool deviceChanged)
    {
        var mode = OutputModeIndex == 1 ? OutputMode.Exclusive : OutputMode.Shared;
        Settings.OutputMode = mode;
        if (deviceChanged && SelectedDevice is not null)
        {
            // 只有用户显式选择设备才更新“上次使用的设备”；自动回退不能覆盖偏好。
            Settings.OutputDeviceId = SelectedDevice.Id;
        }

        var selection = OutputDeviceSelector.Select(Devices, Settings.OutputDeviceId);
        _host.Player.ConfigureOutput(selection.IsPreferredAvailable ? Settings.OutputDeviceId : null, mode);
        OutputDescription = ComposeOutputDescription(selection);
        // 用户显式切换设备 / 模式时切换到对应的音量记忆（ADR-033）。
        ApplyVolumeForContext(selection.Device?.Id, mode);
        QueueSettingsSave();
        SetStatus($"输出已切换：{selection.Device?.FriendlyName ?? "系统默认"} · {(mode == OutputMode.Exclusive ? "独占" : "共享")}");
    }

    // =====================================================================
    // Settings / configuration
    // =====================================================================

    [RelayCommand]
    private async Task ExportConfigurationAsync()
    {
        var path = _dialogs.PickSaveFile("EchoGarage 配置 (*.json)|*.json", "echogarage-settings.json");
        if (path is null)
        {
            return;
        }

        try
        {
            PersistCurrentLayout();
            await _host.Settings.ExportAsync(path);
            SetStatus($"配置已导出：{path}");
        }
        catch (Exception ex)
        {
            _dialogs.Error($"导出失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task ImportConfigurationAsync()
    {
        var path = _dialogs.PickOpenFile("EchoGarage 配置 (*.json)|*.json");
        if (path is null)
        {
            return;
        }

        if (!_dialogs.Confirm("导入配置会覆盖当前的播放器设置（不会影响媒体库和播放列表）。继续吗？"))
        {
            return;
        }

        try
        {
            await _host.Settings.ImportAsync(path);
            if (_isDisposed)
            {
                return;
            }

            OnPropertyChanged(nameof(Settings));

            Presets.Clear();
            foreach (var preset in Settings.ColumnPresets)
            {
                Presets.Add(preset);
            }

            CurrentLayout = SelectedSource?.Kind == SourceKind.Playlist && SelectedSource.Playlist is not null
                ? ViewLayoutFactory.Deserialize(SelectedSource.Playlist.ViewLayoutJson)
                : ViewLayoutFactory.Normalize(Settings.LibraryLayout.Clone());

            _suppressSettingsWriteBack = true;
            try
            {
                ShowAlbumPanel = Settings.ShowAlbumPanel;
                PlayMode = Settings.PlaybackMode;
                IsWaveformMode = Settings.SeekBarMode == SeekBarMode.Waveform;
            }
            finally
            {
                _suppressSettingsWriteBack = false;
            }

            _host.Bpm.UnloadRuntime();
            RefreshNowPlayingBpmDisplay();
            SyncVolumeCeilingsFromSettings();
            OnPropertyChanged(nameof(VolumeToolTip));
            // 强制接下来的设备刷新按导入的音量记忆重新加载显示音量（ADR-033）。
            _volumeContextKey = null;
            await RefreshDevicesAsync();
            if (_isDisposed)
            {
                return;
            }

            _suppressThemeApply = true;
            try
            {
                ThemeIndex = (int)Settings.Theme;
            }
            finally
            {
                _suppressThemeApply = false;
            }

            ThemeManager.Apply(Settings.Theme);
            RefreshVisualizer();
            NotifyHotkeysChanged();

            ApplySortAndGrouping();
            LayoutChanged?.Invoke(this, EventArgs.Empty);
            SortChanged?.Invoke(this, EventArgs.Empty);
            SetStatus("配置已导入");
        }
        catch (Exception ex)
        {
            _host.Logger.Error("Importing configuration failed", ex);
            _dialogs.Error($"导入失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void RegisterDefaultPlayer()
    {
        // Registration is opt-in and per-extension; nothing is registered at startup.
        _dialogs.ShowFileAssociations(_host);
        SetStatus("文件关联注册需要手动确认");
    }
}
