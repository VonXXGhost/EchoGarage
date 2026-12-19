using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using EchoGarage.App.Controls;
using EchoGarage.App.Services;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App.Views;

/// <summary>Editor for conversion presets and the external encoder locations.</summary>
public partial class ConversionSettingsWindow : ThemedWindow
{
    private static readonly ConversionFormat[] Formats =
    [
        ConversionFormat.Aac, ConversionFormat.Flac, ConversionFormat.Mp3, ConversionFormat.Wav
    ];

    private static readonly string[] FormatLabels =
    [
        "AAC (Nero)", "FLAC", "MP3 (LAME)", "WAV"
    ];

    private static readonly ConversionRateMode[] RateModes =
    [
        ConversionRateMode.Vbr, ConversionRateMode.Abr, ConversionRateMode.Cbr
    ];

    private static readonly string[] RateModeLabels =
    [
        "VBR（质量）", "ABR（平均码率）", "CBR（固定码率）"
    ];

    private static readonly ConversionBitDepth[] BitDepths =
    [
        ConversionBitDepth.Source, ConversionBitDepth.Pcm16, ConversionBitDepth.Pcm24
    ];

    private static readonly string[] BitDepthLabels =
    [
        "跟随源", "16-bit", "24-bit"
    ];

    private static readonly ConversionOutputMode[] OutputModes =
    [
        ConversionOutputMode.SourceFolder, ConversionOutputMode.CustomFolder
    ];

    private static readonly string[] OutputModeLabels =
    [
        "源文件所在文件夹", "自定义文件夹"
    ];

    private static readonly ConversionConflictPolicy[] ConflictPolicies =
    [
        ConversionConflictPolicy.Ask, ConversionConflictPolicy.Skip,
        ConversionConflictPolicy.Overwrite, ConversionConflictPolicy.Rename
    ];

    private static readonly string[] ConflictLabels =
    [
        "询问（推荐）", "跳过已存在的文件", "覆盖已存在的文件", "自动重命名"
    ];

    private static readonly ConversionResampleProfile[] ResampleProfiles =
    [
        ConversionResampleProfile.Standard, ConversionResampleProfile.High, ConversionResampleProfile.Insane
    ];

    private static readonly string[] ResampleProfileLabels =
    [
        "标准（快）", "高（默认）", "最高（慢）"
    ];

    private static readonly int[] SampleRates = [0, 44100, 48000, 88200, 96000, 176400, 192000];

    private static readonly string[] SampleRateLabels =
    [
        "跟随源", "44100 Hz", "48000 Hz", "88200 Hz", "96000 Hz", "176400 Hz", "192000 Hz"
    ];

    private static readonly Track PreviewTrack = new()
    {
        Title = "Demo Track 01",
        Artist = "Demo Artist",
        Album = "Demo Album A",
        AlbumArtist = "Demo Artist",
        Composer = "Demo Composer",
        Genre = "Pop",
        Year = 2026,
        TrackNumber = 1,
        DiscNumber = 1,
        Codec = "FLAC",
        Path = @"C:\Music\Demo Track 01.flac"
    };

    private readonly IDialogService _dialogs;
    private readonly List<ConversionPreset> _presets;
    private readonly IReadOnlyList<HotkeyBinding> _playbackHotkeys;
    private readonly Dictionary<ConversionPreset, Dictionary<ConversionFormat, int>> _qualityByFormat = [];
    private ConversionPreset? _loadedPreset;
    private ConversionFormat _loadedFormat;
    private string _savedSnapshot;
    private bool _loading;

    public ConversionSettingsWindow(
        IReadOnlyList<ConversionPreset> presets,
        IDialogService dialogs,
        IReadOnlyList<HotkeyBinding>? playbackHotkeys = null)
    {
        InitializeComponent();
        _dialogs = dialogs;
        _playbackHotkeys = playbackHotkeys ?? [];
        _presets = presets.Select(preset => preset.Clone()).ToList();
        if (_presets.Count == 0)
        {
            _presets.Add(ConversionPresetFactory.CreateDefaultPreset());
        }

        _savedSnapshot = SerializePresets(_presets);
        PopulateStaticOptions();
        TemplateBox.TextChanged += (_, _) =>
        {
            if (!_loading)
            {
                UpdateTemplatePreview();
            }
        };
        OutputFolderBox.TextChanged += (_, _) =>
        {
            if (!_loading)
            {
                UpdateTemplatePreview();
            }
        };
        PresetList.ItemsSource = _presets;
        PresetList.SelectedIndex = 0;
        if (Current is not null && _loadedPreset is null)
        {
            LoadEditor(Current);
        }
    }

    public ConversionSettingsResult? Result { get; private set; }

    private void PopulateStaticOptions()
    {
        FormatBox.ItemsSource = FormatLabels;
        RateModeBox.ItemsSource = RateModeLabels;
        BitDepthBox.ItemsSource = BitDepthLabels;
        OutputModeBox.ItemsSource = OutputModeLabels;
        ConflictBox.ItemsSource = ConflictLabels;
        ProfileBox.ItemsSource = ResampleProfileLabels;
        SampleRateBox.ItemsSource = SampleRateLabels;
    }

    private ConversionPreset? Current => PresetList.SelectedItem as ConversionPreset;

    private void OnPresetSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        if (_loadedPreset is not null && _presets.Contains(_loadedPreset) && !ReferenceEquals(_loadedPreset, Current))
        {
            CommitEditor(_loadedPreset);
        }

        LoadEditor(Current);
    }

    private void LoadEditor(ConversionPreset? preset)
    {
        if (preset is null)
        {
            _loadedPreset = null;
            return;
        }

        if (HotkeyBox.IsCapturing)
        {
            HotkeyBox.CancelCapture();
        }

        _loading = true;
        try
        {
            _loadedPreset = preset;
            _loadedFormat = preset.Format;
            GetOrCreateFormatQualityMap(preset)[preset.Format] = preset.Quality;

            NameBox.Text = preset.Name;
            FormatBox.SelectedIndex = Array.IndexOf(Formats, preset.Format);
            RateModeBox.SelectedIndex = Array.IndexOf(RateModes, preset.RateMode);
            QualityBox.Text = FormatQualityValue(preset.Quality, preset.Format);
            BitrateBox.Text = preset.BitrateKbps.ToString();
            BitDepthBox.SelectedIndex = Array.IndexOf(BitDepths, preset.BitDepth);
            OutputModeBox.SelectedIndex = Array.IndexOf(OutputModes, preset.OutputMode);
            OutputFolderBox.Text = preset.OutputFolder;
            TemplateBox.Text = preset.FileNameTemplate;
            ConflictBox.SelectedIndex = Array.IndexOf(ConflictPolicies, preset.ConflictPolicy);
            ResampleCheck.IsChecked = preset.Resample;
            SampleRateBox.SelectedIndex = Math.Max(0, Array.IndexOf(SampleRates, preset.TargetSampleRate));
            ProfileBox.SelectedIndex = Array.IndexOf(ResampleProfiles, preset.ResampleProfile);
            CopyTagsCheck.IsChecked = preset.CopyTags;
            CopyCoverCheck.IsChecked = preset.CopyCover;
            HotkeyBox.Gesture = preset.Hotkey;
            HotkeyGlobalCheck.IsChecked = preset.HotkeyGlobal && !string.IsNullOrWhiteSpace(preset.Hotkey);
            UpdateFormatUi();
            UpdateOutputModeUi();
            UpdateResampleUi();
            UpdateTemplatePreview();
        }
        finally
        {
            _loading = false;
        }
    }

    private void CommitEditor(ConversionPreset? target = null)
    {
        var preset = target ?? _loadedPreset ?? Current;
        if (preset is null)
        {
            return;
        }

        preset.Name = NameBox.Text.Trim();
        if (FormatBox.SelectedIndex >= 0)
        {
            preset.Format = Formats[FormatBox.SelectedIndex];
        }

        if (RateModeBox.SelectedIndex >= 0)
        {
            preset.RateMode = RateModes[RateModeBox.SelectedIndex];
        }

        var fallbackQuality = GetFormatQualityOrDefault(preset, preset.Format);
        preset.Quality = ParseQualityValue(QualityBox.Text.Trim(), preset.Format, fallbackQuality);
        GetOrCreateFormatQualityMap(preset)[preset.Format] = preset.Quality;

        preset.BitrateKbps = int.TryParse(BitrateBox.Text.Trim(), out var bitrate) ? bitrate : preset.BitrateKbps;
        if (BitDepthBox.SelectedIndex >= 0)
        {
            preset.BitDepth = BitDepths[BitDepthBox.SelectedIndex];
        }

        if (OutputModeBox.SelectedIndex >= 0)
        {
            preset.OutputMode = OutputModes[OutputModeBox.SelectedIndex];
        }

        preset.OutputFolder = OutputFolderBox.Text.Trim();
        preset.FileNameTemplate = TemplateBox.Text.Trim();
        if (ConflictBox.SelectedIndex >= 0)
        {
            preset.ConflictPolicy = ConflictPolicies[ConflictBox.SelectedIndex];
        }

        preset.Resample = ResampleCheck.IsChecked == true;
        preset.TargetSampleRate = SampleRateBox.SelectedIndex >= 0 ? SampleRates[SampleRateBox.SelectedIndex] : 0;
        if (ProfileBox.SelectedIndex >= 0)
        {
            preset.ResampleProfile = ResampleProfiles[ProfileBox.SelectedIndex];
        }

        preset.CopyTags = CopyTagsCheck.IsChecked == true;
        preset.CopyCover = CopyCoverCheck.IsChecked == true;
        preset.Hotkey = HotkeyBox.Gesture.Trim();
        preset.HotkeyGlobal = preset.Hotkey.Length > 0 && HotkeyGlobalCheck.IsChecked == true;
        PresetList.Items.Refresh();
    }

    private void UpdateFormatUi()
    {
        if (FormatBox.SelectedIndex < 0)
        {
            return;
        }

        var format = Formats[FormatBox.SelectedIndex];
        var mode = RateModeBox.SelectedIndex >= 0 ? RateModes[RateModeBox.SelectedIndex] : ConversionRateMode.Vbr;
        var supportsRate = format is ConversionFormat.Aac or ConversionFormat.Mp3;
        var isFlac = format == ConversionFormat.Flac;

        // Only show the settings that actually apply to the selected format / rate mode.
        SetVisible(supportsRate, RateModeLabel, RateModeBox);
        SetVisible(isFlac || (supportsRate && mode == ConversionRateMode.Vbr), QualityLabel, QualityBox);
        QualityLabel.Text = format switch
        {
            ConversionFormat.Aac => "质量 q (0–1)",
            ConversionFormat.Mp3 => "质量 (0–9)",
            ConversionFormat.Flac => "压缩级别 (0–8)",
            _ => "质量"
        };
        SetVisible(supportsRate && mode != ConversionRateMode.Vbr, BitrateLabel, BitrateBox);
        SetVisible(format is ConversionFormat.Flac or ConversionFormat.Wav, BitDepthLabel, BitDepthBox);
    }

    private void UpdateOutputModeUi()
    {
        var customFolder = OutputModeBox.SelectedIndex == 1;
        SetVisible(customFolder, OutputFolderLabel, OutputFolderBox, BrowseOutputFolderButton);
    }

    private void UpdateTemplatePreview()
    {
        var format = FormatBox.SelectedIndex >= 0 ? Formats[FormatBox.SelectedIndex] : ConversionFormat.Flac;
        var outputMode = OutputModeBox.SelectedIndex >= 0 ? OutputModes[OutputModeBox.SelectedIndex] : ConversionOutputMode.SourceFolder;
        var previewPreset = new ConversionPreset
        {
            Format = format,
            OutputMode = outputMode,
            OutputFolder = OutputFolderBox.Text.Trim(),
            FileNameTemplate = TemplateBox.Text.Trim()
        };

        var previewPath = ConversionNaming.TryResolveOutputPath(previewPreset, PreviewTrack)
            ?? ConversionNaming.BuildRelativePath(previewPreset, PreviewTrack);
        TemplatePreviewText.Text = $"示例输出：{previewPath}";
        TemplatePreviewText.ToolTip = previewPath;
    }

    private void UpdateResampleUi()
    {
        var enabled = ResampleCheck.IsChecked == true;
        SetVisible(enabled, SampleRateLabel, SampleRateBox);
        SetVisible(enabled, ProfileLabel, ProfileBox);
    }

    private static void SetVisible(bool visible, params FrameworkElement[] elements)
    {
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        foreach (var element in elements)
        {
            element.Visibility = visibility;
        }
    }

    /// <summary>Nero AAC exposes its VBR quality as a q value in the 0.00–1.00 range.</summary>
    private static string FormatQualityValue(int quality, ConversionFormat format) =>
        format == ConversionFormat.Aac
            ? (Math.Clamp(quality, 0, 100) / 100.0).ToString("0.00", CultureInfo.InvariantCulture)
            : quality.ToString(CultureInfo.InvariantCulture);

    private static int ParseQualityValue(string text, ConversionFormat format, int fallback)
    {
        if (format == ConversionFormat.Aac)
        {
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var quality)
                ? (int)Math.Round(Math.Clamp(quality, 0, 1) * 100)
                : fallback;
        }

        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;
    }

    private void SetStatus(string message, bool error)
    {
        StatusText.Text = message;
        StatusText.Foreground = (Brush)FindResource(error ? "DangerBrush" : "TextMutedBrush");
    }

    private void OnFormatSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        if (FormatBox.SelectedIndex >= 0 && (_loadedPreset ?? Current) is { } preset)
        {
            var oldQuality = ParseQualityValue(
                QualityBox.Text.Trim(),
                _loadedFormat,
                GetFormatQualityOrDefault(preset, _loadedFormat));
            GetOrCreateFormatQualityMap(preset)[_loadedFormat] = oldQuality;

            var newFormat = Formats[FormatBox.SelectedIndex];
            var newQuality = GetFormatQualityOrDefault(preset, newFormat);
            _loadedFormat = newFormat;
            UpdateFormatUi();
            QualityBox.Text = FormatQualityValue(newQuality, newFormat);
        }
        else
        {
            UpdateFormatUi();
        }

        UpdateTemplatePreview();
    }

    private void OnRateModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        UpdateFormatUi();
    }

    private Dictionary<ConversionFormat, int> GetOrCreateFormatQualityMap(ConversionPreset preset)
    {
        if (!_qualityByFormat.TryGetValue(preset, out var map))
        {
            map = [];
            _qualityByFormat[preset] = map;
        }

        return map;
    }

    private int GetFormatQualityOrDefault(ConversionPreset preset, ConversionFormat format)
    {
        if (_qualityByFormat.TryGetValue(preset, out var map) && map.TryGetValue(format, out var cached))
        {
            return cached;
        }

        return DefaultQualityForFormat(format);
    }

    private static int DefaultQualityForFormat(ConversionFormat format) => format switch
    {
        ConversionFormat.Aac => 100,
        ConversionFormat.Mp3 => 2,
        ConversionFormat.Flac => 5,
        _ => 0
    };

    private void OnOutputModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        UpdateOutputModeUi();
        UpdateTemplatePreview();
    }

    private void OnResampleChanged(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        UpdateResampleUi();
    }

    private void OnNewPresetClick(object sender, RoutedEventArgs e)
    {
        CommitEditor();
        var preset = ConversionPresetFactory.CreateDefaultPreset();
        preset.Name = "新预设";
        _presets.Add(preset);
        RefreshList(_presets.Count - 1);
    }

    private void OnDuplicatePresetClick(object sender, RoutedEventArgs e)
    {
        CommitEditor();
        var preset = Current?.Clone() ?? ConversionPresetFactory.CreateDefaultPreset();
        preset.Id = Guid.NewGuid().ToString("N");
        preset.Name = string.IsNullOrWhiteSpace(preset.Name) ? "预设副本" : $"{preset.Name} 副本";
        _presets.Add(preset);
        RefreshList(_presets.Count - 1);
    }

    private void OnDeletePresetClick(object sender, RoutedEventArgs e)
    {
        if (_presets.Count <= 1)
        {
            SetStatus("至少保留一个预设。", error: true);
            return;
        }

        var index = Math.Max(0, PresetList.SelectedIndex);
        _qualityByFormat.Remove(_presets[index]);
        _presets.RemoveAt(index);
        _loadedPreset = null;
        RefreshList(Math.Min(index, _presets.Count - 1));
    }

    private void RefreshList(int selectIndex)
    {
        _loading = true;
        try
        {
            PresetList.ItemsSource = null;
            PresetList.ItemsSource = _presets;
            PresetList.SelectedIndex = Math.Clamp(selectIndex, 0, _presets.Count - 1);
        }
        finally
        {
            _loading = false;
        }

        LoadEditor(Current);
    }

    private void OnBrowseOutputFolderClick(object sender, RoutedEventArgs e)
    {
        var folder = _dialogs.PickFolder("选择输出文件夹", OutputFolderBox.Text);
        if (!string.IsNullOrEmpty(folder))
        {
            OutputFolderBox.Text = folder;
        }
    }

    private void OnHotkeyGestureCommitted(object sender, HotkeyGestureCommittedEventArgs e)
    {
        if (_loading || sender is not HotkeyCaptureButton button)
        {
            return;
        }

        var preset = Current;
        if (preset is null)
        {
            return;
        }

        preset.Hotkey = e.Gesture;
        if (preset.Hotkey.Length == 0)
        {
            HotkeyGlobalCheck.IsChecked = false;
            SetStatus("已清除快捷键。", error: false);
            return;
        }

        var canonical = CanonicalHotkey(e.Gesture);
        var other = _presets.FirstOrDefault(p =>
            !ReferenceEquals(p, preset) &&
            CanonicalHotkey(p.Hotkey) is { Length: > 0 } existing &&
            string.Equals(existing, canonical, StringComparison.OrdinalIgnoreCase));
        if (other is not null)
        {
            button.Gesture = e.PreviousGesture;
            preset.Hotkey = e.PreviousGesture;
            SetStatus($"快捷键“{HotkeyGesture.FormatDisplay(canonical)}”已被预设“{DisplayName(other)}”使用。", error: true);
            return;
        }

        var playbackConflict = FindPlaybackHotkeyConflict(canonical);
        if (playbackConflict is not null)
        {
            button.Gesture = e.PreviousGesture;
            preset.Hotkey = e.PreviousGesture;
            SetStatus($"快捷键“{HotkeyGesture.FormatDisplay(canonical)}”已被播放器快捷键“{SettingsWindow.GetHotkeyActionLabel(playbackConflict.Action)}”使用。", error: true);
            return;
        }

        SetStatus($"快捷键已设置为 {HotkeyGesture.FormatDisplay(canonical)}。", error: false);
    }

    private void OnHotkeyGlobalChanged(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        if (HotkeyGlobalCheck.IsChecked == true && string.IsNullOrWhiteSpace(HotkeyBox.Gesture))
        {
            HotkeyGlobalCheck.IsChecked = false;
            SetStatus("请先绑定快捷键，再勾选“全局”。", error: true);
        }
    }

    /// <summary>Validates and canonicalizes the shortcuts of every preset before saving.</summary>
    private bool ValidatePresetHotkeys()
    {
        var gestures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var preset in _presets)
        {
            var text = preset.Hotkey.Trim();
            if (text.Length == 0)
            {
                preset.Hotkey = string.Empty;
                preset.HotkeyGlobal = false;
                continue;
            }

            if (!HotkeyGesture.TryParse(text, out var gesture) || gesture is null)
            {
                SetStatus($"预设“{DisplayName(preset)}”的快捷键“{text}”格式无效。", error: true);
                return false;
            }

            var canonical = gesture.ToString();
            if (gestures.TryGetValue(canonical, out var other))
            {
                SetStatus($"快捷键“{HotkeyGesture.FormatDisplay(canonical)}”被“{other}”和“{DisplayName(preset)}”重复使用。", error: true);
                return false;
            }

            var playbackConflict = FindPlaybackHotkeyConflict(canonical);
            if (playbackConflict is not null)
            {
                SetStatus($"预设“{DisplayName(preset)}”的快捷键“{HotkeyGesture.FormatDisplay(canonical)}”与播放器快捷键“{SettingsWindow.GetHotkeyActionLabel(playbackConflict.Action)}”冲突。", error: true);
                return false;
            }

            gestures[canonical] = DisplayName(preset);
            preset.Hotkey = canonical;
        }

        return true;
    }

    private HotkeyBinding? FindPlaybackHotkeyConflict(string canonicalGesture) =>
        _playbackHotkeys.FirstOrDefault(binding =>
            !string.IsNullOrWhiteSpace(binding.Gesture) &&
            string.Equals(CanonicalHotkey(binding.Gesture), canonicalGesture, StringComparison.OrdinalIgnoreCase));

    private static string CanonicalHotkey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return HotkeyGesture.TryParse(text, out var gesture) && gesture is not null
            ? gesture.ToString()
            : text.Trim();
    }

    private static string DisplayName(ConversionPreset preset) =>
        string.IsNullOrWhiteSpace(preset.Name) ? "未命名预设" : preset.Name.Trim();

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        CommitEditor();
        if (!ValidatePresetHotkeys())
        {
            return;
        }

        var selectedIndex = PresetList.SelectedIndex;
        var presets = ConversionPresetFactory.NormalizeAll(_presets, _playbackHotkeys, null);
        _presets.Clear();
        _presets.AddRange(presets);
        _qualityByFormat.Clear();
        _loadedPreset = null;
        _savedSnapshot = SerializePresets(_presets);
        RefreshList(Math.Clamp(selectedIndex, 0, _presets.Count - 1));
        Result = new ConversionSettingsResult(presets);
        SetStatus("已保存。", error: false);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) =>
        CloseWithUnsavedCheck();

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (HasUnsavedChanges() &&
            !_dialogs.Confirm("有尚未保存的更改，确定放弃并关闭吗？", "转换器设置"))
        {
            e.Cancel = true;
            return;
        }

        // Saving applies changes in place; closing afterwards should keep them.
        if (DialogResult is null && Result is not null)
        {
            DialogResult = true;
        }
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            // The capture control handles Esc itself; do not close the dialog while capturing.
            if (HotkeyBox.IsCapturing)
            {
                return;
            }

            e.Handled = true;
            CloseWithUnsavedCheck();
        }
    }

    private void CloseWithUnsavedCheck()
    {
        try
        {
            DialogResult = Result is not null;
        }
        catch (InvalidOperationException)
        {
            Close();
        }
    }

    private bool HasUnsavedChanges()
    {
        CommitEditor();
        return !string.Equals(SerializePresets(_presets), _savedSnapshot, StringComparison.Ordinal);
    }

    private static string SerializePresets(IReadOnlyList<ConversionPreset> presets) =>
        JsonSerializer.Serialize(presets, JsonDefaults.Options);
}
