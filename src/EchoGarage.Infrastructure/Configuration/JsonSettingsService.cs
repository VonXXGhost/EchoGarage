using System.Text.Json;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.Infrastructure.Configuration;

public sealed class JsonSettingsService : ISettingsService
{
    private readonly AppPaths _paths;
    private readonly IAppLogger _logger;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private AppSettings _current = new();

    public JsonSettingsService(AppPaths paths, IAppLogger logger)
    {
        _paths = paths;
        _logger = logger;
        _paths.EnsureCreated();
    }

    public AppSettings Current => _current;
    public event EventHandler<AppSettings>? Changed;

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        AppSettings settings;
        string? originalJson = null;
        var shouldSave = false;

        if (!File.Exists(_paths.SettingsFile))
        {
            settings = CreateDefaultSettings();
            shouldSave = true;
            _logger.Info($"No settings file found; creating defaults at {_paths.SettingsFile}");
        }
        else
        {
            try
            {
                originalJson = await File.ReadAllTextAsync(_paths.SettingsFile, cancellationToken).ConfigureAwait(false);
                settings = JsonSerializer.Deserialize<AppSettings>(originalJson, JsonDefaults.Options)
                    ?? CreateDefaultSettings();
            }
            catch (Exception ex)
            {
                _logger.Error($"Failed to read settings file {_paths.SettingsFile}; using defaults.", ex);
                TryBackupCorruptSettings();
                settings = CreateDefaultSettings();
                shouldSave = true;
            }
        }

        _current = Normalize(settings);
        if (!shouldSave)
        {
            var normalizedJson = JsonSerializer.Serialize(_current, JsonDefaults.Options);
            shouldSave = !string.Equals(originalJson, normalizedJson, StringComparison.Ordinal);
        }

        if (shouldSave)
        {
            await SaveInternalAsync(cancellationToken).ConfigureAwait(false);
        }

        Changed?.Invoke(this, _current);
    }

    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        await SaveInternalAsync(cancellationToken).ConfigureAwait(false);
        Changed?.Invoke(this, _current);
    }

    /// <summary>
    /// Synchronous write used during process shutdown, when awaiting continuations is unsafe.
    /// </summary>
    public void SaveImmediately()
    {
        _writeGate.Wait();
        string? temp = null;
        try
        {
            _current = Normalize(_current);
            Directory.CreateDirectory(_paths.ConfigDirectory);
            temp = $"{_paths.SettingsFile}.tmp.{Guid.NewGuid():N}";
            var json = JsonSerializer.Serialize(_current, JsonDefaults.Options);
            File.WriteAllText(temp, json);
            File.Move(temp, _paths.SettingsFile, true);
        }
        finally
        {
            CleanupTempFile(temp);
            _writeGate.Release();
        }
    }

    public async Task ExportAsync(string path, CancellationToken cancellationToken = default)
    {
        var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(Normalize(_current), JsonDefaults.Options);
        await File.WriteAllTextAsync(path, json, cancellationToken);
        _logger.Info($"Settings exported to {path}");
    }

    public async Task ImportAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = File.OpenRead(path);
        var imported = await JsonSerializer.DeserializeAsync<AppSettings>(stream, JsonDefaults.Options, cancellationToken)
            ?? throw new InvalidDataException("配置文件为空或格式不正确。");

        _current = Normalize(imported);
        await SaveInternalAsync(cancellationToken);
        _logger.Info($"Settings imported from {path}");
        Changed?.Invoke(this, _current);
    }

    private async Task SaveInternalAsync(CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? temp = null;
        try
        {
            _current = Normalize(_current);
            Directory.CreateDirectory(_paths.ConfigDirectory);
            temp = $"{_paths.SettingsFile}.tmp.{Guid.NewGuid():N}";
            var json = JsonSerializer.Serialize(_current, JsonDefaults.Options);
            await File.WriteAllTextAsync(temp, json, cancellationToken).ConfigureAwait(false);
            File.Move(temp, _paths.SettingsFile, true);
        }
        finally
        {
            CleanupTempFile(temp);
            _writeGate.Release();
        }
    }

    private static void CleanupTempFile(string? temp)
    {
        if (temp is null)
        {
            return;
        }

        try
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
        catch
        {
            // Best effort.
        }
    }

    private AppSettings CreateDefaultSettings()
    {
        var settings = new AppSettings
        {
            CacheDirectory = _paths.DefaultCacheDirectory,
            ColumnPresets = ViewLayoutFactory.CreateBuiltInPresets(),
            LibraryLayout = ViewLayoutFactory.CreateDefault()
        };
        Directory.CreateDirectory(settings.CacheDirectory);
        return settings;
    }

    private AppSettings Normalize(AppSettings settings)
    {
        settings.SchemaVersion = Math.Max(1, settings.SchemaVersion);
        if (!Enum.IsDefined(settings.Theme))
        {
            settings.Theme = ThemeKind.PureStudio;
        }

        settings.Volume = Math.Clamp(settings.Volume, 0, 1);
        settings.VolumeCeilings ??= new OutputVolumeCeilings();
        settings.VolumeCeilings.Shared = OutputVolumeResolver.ClampCeiling(settings.VolumeCeilings.Shared);
        settings.VolumeCeilings.Exclusive = OutputVolumeResolver.ClampCeiling(settings.VolumeCeilings.Exclusive);
        settings.DeviceVolumes = OutputVolumeResolver.NormalizeMemories(settings.DeviceVolumes, _logger);
        // 记住的输出设备 ID：空白视为“跟随系统默认”，避免导入的脏数据让播放器去查空设备。
        settings.OutputDeviceId = string.IsNullOrWhiteSpace(settings.OutputDeviceId)
            ? null
            : settings.OutputDeviceId.Trim();
        // 只在启动时用于定位 / 选中上一次的曲目；空白路径没有意义，统一折叠为 null。
        settings.LastPlayedTrackPath = string.IsNullOrWhiteSpace(settings.LastPlayedTrackPath)
            ? null
            : settings.LastPlayedTrackPath.Trim();
        if (!Enum.IsDefined(settings.OutputMode))
        {
            settings.OutputMode = OutputMode.Shared;
        }
        if (!Enum.IsDefined(settings.SeekBarMode))
        {
            settings.SeekBarMode = SeekBarMode.Waveform;
        }
        settings.WindowWidth = Math.Clamp(settings.WindowWidth, 960, 10000);
        settings.WindowHeight = Math.Clamp(settings.WindowHeight, 600, 10000);
        settings.SidebarWidth = Math.Clamp(settings.SidebarWidth, 170, 420);
        settings.AlbumPanelWidth = Math.Clamp(settings.AlbumPanelWidth, 240, 520);
        settings.CacheDirectory = _paths.ResolveCacheDirectory(settings.CacheDirectory);
        settings.LibraryLayout = ViewLayoutFactory.Normalize(settings.LibraryLayout);
        settings.ColumnPresets ??= [];
        settings.FileDestinations = FileDestinations.Normalize(settings.FileDestinations);
        // 流派字典：去空白、折叠空格、忽略大小写去重并限制条目数；保留用户设置的大小写（ADR-035）。
        settings.GenreDictionary = TagGenreText.NormalizeEntries(settings.GenreDictionary);
        settings.Hotkeys = NormalizeHotkeys(settings.Hotkeys);
        settings.TagNormalizationRules = TagNormalization.NormalizeRules(settings.TagNormalizationRules, _logger);
        settings.ConversionPresets = ConversionPresetFactory.NormalizeAll(settings.ConversionPresets, settings.Hotkeys, _logger);
        settings.Encoders = ConversionPresetFactory.NormalizeEncoders(settings.Encoders);
        if (!double.IsFinite(settings.LoudnessDefaultTargetLufs))
        {
            settings.LoudnessDefaultTargetLufs = -10.0;
        }

        settings.LoudnessDefaultTargetLufs = Math.Round(
            Math.Clamp(settings.LoudnessDefaultTargetLufs, -60.0, 0.0), 1, MidpointRounding.AwayFromZero);
        settings.Network = NetworkSettings.Normalize(settings.Network);
        settings.WebTags = WebTagSettings.Normalize(settings.WebTags);
        settings.Visualization = VisualizationSettings.Normalize(settings.Visualization);
        settings.Bpm = BpmSettings.Normalize(settings.Bpm);

        var builtIns = ViewLayoutFactory.CreateBuiltInPresets();
        foreach (var builtIn in builtIns)
        {
            if (!settings.ColumnPresets.Any(p => string.Equals(p.Name, builtIn.Name, StringComparison.OrdinalIgnoreCase)))
            {
                settings.ColumnPresets.Add(builtIn);
            }
        }

        foreach (var preset in settings.ColumnPresets)
        {
            preset.Name = preset.Name.Trim();
            preset.Columns = ViewLayoutFactory.Normalize(new PlaylistViewLayout { Columns = preset.Columns }).Columns;
        }

        settings.ColumnPresets = settings.ColumnPresets
            .Where(p => !string.IsNullOrWhiteSpace(p.Name))
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        try
        {
            Directory.CreateDirectory(settings.CacheDirectory);
        }
        catch (Exception ex)
        {
            _logger.Warn($"Configured cache directory is unavailable ({settings.CacheDirectory}): {ex.Message}. Falling back to default.");
            settings.CacheDirectory = _paths.DefaultCacheDirectory;
            Directory.CreateDirectory(settings.CacheDirectory);
        }

        return settings;
    }

    /// <summary>
    /// Drops malformed/duplicate hotkey entries, canonicalizes the gesture text and keeps at
    /// most one binding per action so the UI and the global registrations stay unambiguous.
    /// </summary>
    private static List<HotkeyBinding> NormalizeHotkeys(List<HotkeyBinding>? bindings)
    {
        if (bindings is null || bindings.Count == 0)
        {
            return [];
        }

        var result = new List<HotkeyBinding>();
        var gestures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var actions = new HashSet<HotkeyAction>();

        foreach (var binding in bindings)
        {
            if (binding is null || !Enum.IsDefined(binding.Action))
            {
                continue;
            }

            if (!HotkeyGesture.TryParse(binding.Gesture, out var gesture) || gesture is null)
            {
                continue;
            }

            var canonical = gesture.ToString();
            if (!gestures.Add(canonical) || !actions.Add(binding.Action))
            {
                continue;
            }

            result.Add(new HotkeyBinding
            {
                Action = binding.Action,
                Gesture = canonical,
                Global = binding.Global
            });
        }

        return result;
    }

    private void TryBackupCorruptSettings()
    {
        try
        {
            var backup = _paths.SettingsFile + $".corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(_paths.SettingsFile, backup, true);
        }
        catch
        {
            // Best effort.
        }
    }
}
