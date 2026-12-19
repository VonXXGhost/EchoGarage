using System.Text;
using System.Text.Json;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.Infrastructure.Configuration;

public sealed class JsonSettingsService : ISettingsService
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private const int MaxReadRetries = 3;
    private const int ReadRetryBaseDelayMs = 50;

    private readonly AppPaths _paths;
    private readonly IAppLogger _logger;
    private readonly object _stateGate = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private AppSettings _current = new();
    private volatile bool _loaded;
    private long _saveRevision;
    private long _lastWrittenRevision;
    private string? _lastSavedJson;
    private string? _verifiedCacheDirectory;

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
        AppSettings loaded;
        string? originalJson = null;
        var shouldSave = false;
        var readFailedTransiently = false;

        if (!File.Exists(_paths.SettingsFile))
        {
            loaded = Normalize(CreateDefaultSettings());
            shouldSave = true;
            _logger.Info($"No settings file found; creating defaults at {_paths.SettingsFile}");
        }
        else
        {
            try
            {
                originalJson = await ReadSettingsTextWithRetryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                readFailedTransiently = true;
                _logger.Error(
                    $"Failed to read settings file {_paths.SettingsFile} after retries; leaving existing file untouched and using in-memory defaults.",
                    ex);
            }

            if (!readFailedTransiently)
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<AppSettings>(originalJson!, JsonDefaults.Options)
                        ?? throw new JsonException("Settings file deserialized to null.");
                    loaded = Normalize(parsed);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.Error($"Settings file {_paths.SettingsFile} is corrupt or invalid; backing up and resetting to defaults.", ex);
                    TryBackupCorruptSettings();
                    loaded = Normalize(CreateDefaultSettings());
                    shouldSave = true;
                }
            }
            else
            {
                loaded = Normalize(CreateDefaultSettings());
            }
        }

        EnsureCacheDirectory(loaded);
        lock (_stateGate)
        {
            _current = loaded;
        }

        if (!readFailedTransiently)
        {
            if (!shouldSave)
            {
                string normalizedJson;
                lock (_stateGate)
                {
                    normalizedJson = JsonSerializer.Serialize(_current, JsonDefaults.Options);
                }

                shouldSave = !string.Equals(originalJson, normalizedJson, StringComparison.Ordinal);
                if (!shouldSave)
                {
                    Volatile.Write(ref _lastSavedJson, normalizedJson);
                }
            }

            if (shouldSave)
            {
                await SaveInternalAsync(durable: true, cancellationToken).ConfigureAwait(false);
            }

            _loaded = true;
        }

        Changed?.Invoke(this, _current);
    }

    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        if (!_loaded)
        {
            _logger.Debug("Settings save skipped because settings have not been loaded yet.");
            return;
        }

        await SaveInternalAsync(durable: false, cancellationToken).ConfigureAwait(false);
        Changed?.Invoke(this, _current);
    }

    /// <summary>
    /// Synchronous write used during process shutdown, when awaiting continuations is unsafe.
    /// </summary>
    public void SaveImmediately()
    {
        if (!_loaded)
        {
            _logger.Debug("Immediate settings save skipped because settings have not been loaded yet.");
            return;
        }

        string json;
        long revision;
        AppSettings snapshot;
        lock (_stateGate)
        {
            _current = Normalize(_current);
            snapshot = _current;
            json = JsonSerializer.Serialize(_current, JsonDefaults.Options);
            revision = Interlocked.Increment(ref _saveRevision);
        }

        EnsureCacheDirectory(snapshot);

        _writeGate.Wait();
        string? temp = null;
        try
        {
            if (string.Equals(json, Volatile.Read(ref _lastSavedJson), StringComparison.Ordinal) &&
                File.Exists(_paths.SettingsFile))
            {
                return;
            }

            Directory.CreateDirectory(_paths.ConfigDirectory);
            temp = $"{_paths.SettingsFile}.tmp.{Guid.NewGuid():N}";
            WriteTextDurable(temp, json);
            File.Move(temp, _paths.SettingsFile, true);
            Volatile.Write(ref _lastWrittenRevision, revision);
            Volatile.Write(ref _lastSavedJson, json);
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

        string json;
        lock (_stateGate)
        {
            json = JsonSerializer.Serialize(Normalize(_current), JsonDefaults.Options);
        }

        await WriteTextDurableAsync(path, json, durable: true, cancellationToken);
        _logger.Info($"Settings exported to {path}");
    }

    public async Task ImportAsync(string path, CancellationToken cancellationToken = default)
    {
        AppSettings imported;
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            imported = await JsonSerializer.DeserializeAsync<AppSettings>(stream, JsonDefaults.Options, cancellationToken)
                ?? throw new InvalidDataException("配置文件为空或格式不正确。");
        }

        await _writeGate.WaitAsync(cancellationToken);
        string? temp = null;
        AppSettings snapshot;
        try
        {
            string json;
            long revision;
            lock (_stateGate)
            {
                snapshot = Normalize(imported);
                _current = snapshot;
                json = JsonSerializer.Serialize(_current, JsonDefaults.Options);
                revision = Interlocked.Increment(ref _saveRevision);
            }

            EnsureCacheDirectory(snapshot);
            Directory.CreateDirectory(_paths.ConfigDirectory);
            temp = $"{_paths.SettingsFile}.tmp.{Guid.NewGuid():N}";
            await WriteTextDurableAsync(temp, json, durable: true, cancellationToken);
            File.Move(temp, _paths.SettingsFile, true);
            Volatile.Write(ref _lastWrittenRevision, revision);
            Volatile.Write(ref _lastSavedJson, json);
            _loaded = true;
        }
        finally
        {
            CleanupTempFile(temp);
            _writeGate.Release();
        }

        _logger.Info($"Settings imported from {path}");
        Changed?.Invoke(this, snapshot);
    }

    private Task SaveInternalAsync(bool durable, CancellationToken cancellationToken)
    {
        // Normalize and serialize synchronously on the caller's thread (typically UI) before awaiting
        // _writeGate so background threads never iterate mutable AppSettings collections concurrently.
        string json;
        long revision;
        AppSettings snapshot;
        lock (_stateGate)
        {
            _current = Normalize(_current);
            snapshot = _current;
            json = JsonSerializer.Serialize(_current, JsonDefaults.Options);
            revision = Interlocked.Increment(ref _saveRevision);
        }

        return WriteSerializedAsync(snapshot, json, revision, durable, cancellationToken);
    }

    private async Task WriteSerializedAsync(
        AppSettings snapshot,
        string json,
        long revision,
        bool durable,
        CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? temp = null;
        try
        {
            // 若已有更新版本完成落盘，跳过乱序到达的旧快照，防止覆盖最新设置。
            if (revision < Volatile.Read(ref _lastWrittenRevision))
            {
                return;
            }

            if (!durable &&
                string.Equals(json, Volatile.Read(ref _lastSavedJson), StringComparison.Ordinal) &&
                File.Exists(_paths.SettingsFile))
            {
                Volatile.Write(ref _lastWrittenRevision, revision);
                return;
            }

            EnsureCacheDirectory(snapshot);
            Directory.CreateDirectory(_paths.ConfigDirectory);
            temp = $"{_paths.SettingsFile}.tmp.{Guid.NewGuid():N}";
            await WriteTextDurableAsync(temp, json, durable, cancellationToken).ConfigureAwait(false);
            File.Move(temp, _paths.SettingsFile, true);
            Volatile.Write(ref _lastWrittenRevision, revision);
            Volatile.Write(ref _lastSavedJson, json);
        }
        finally
        {
            CleanupTempFile(temp);
            _writeGate.Release();
        }
    }

    private async Task<string> ReadSettingsTextWithRetryAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var stream = new FileStream(
                    _paths.SettingsFile,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096,
                    FileOptions.Asynchronous);
                using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true);
                return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < MaxReadRetries)
            {
                var delayMs = ReadRetryBaseDelayMs * (attempt + 1);
                _logger.Warn($"Transient failure reading {_paths.SettingsFile} (attempt {attempt + 1}/{MaxReadRetries}): {ex.Message}; retrying in {delayMs} ms.");
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void WriteTextDurable(string path, string content)
    {
        var bytes = Utf8NoBom.GetBytes(content);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.None);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    private static async Task WriteTextDurableAsync(string path, string content, bool durable, CancellationToken cancellationToken)
    {
        var bytes = Utf8NoBom.GetBytes(content);
        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (durable)
        {
            stream.Flush(flushToDisk: true);
        }
        else
        {
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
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

        if (!double.IsFinite(settings.Volume))
        {
            settings.Volume = 0.75;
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
        settings.WindowWidth = double.IsFinite(settings.WindowWidth) ? Math.Clamp(settings.WindowWidth, 960, 10000) : 1280;
        settings.WindowHeight = double.IsFinite(settings.WindowHeight) ? Math.Clamp(settings.WindowHeight, 600, 10000) : 800;
        settings.SidebarWidth = double.IsFinite(settings.SidebarWidth) ? Math.Clamp(settings.SidebarWidth, 170, 420) : 240;
        settings.AlbumPanelWidth = double.IsFinite(settings.AlbumPanelWidth) ? Math.Clamp(settings.AlbumPanelWidth, 240, 520) : 320;
        settings.CacheDirectory = _paths.ResolveCacheDirectory(settings.CacheDirectory);
        settings.LibraryLayout = ViewLayoutFactory.Normalize(settings.LibraryLayout);
        settings.ColumnPresets = (settings.ColumnPresets ?? [])
            .Where(p => p is not null)
            .ToList();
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
        settings.ChordEngine = ChordEngineSettings.Normalize(settings.ChordEngine);

        var builtIns = ViewLayoutFactory.CreateBuiltInPresets();
        foreach (var builtIn in builtIns)
        {
            if (!settings.ColumnPresets.Any(p => string.Equals(p.Name?.Trim(), builtIn.Name, StringComparison.OrdinalIgnoreCase)))
            {
                settings.ColumnPresets.Add(builtIn);
            }
        }

        foreach (var preset in settings.ColumnPresets)
        {
            preset.Name = preset.Name?.Trim() ?? string.Empty;
            preset.Columns = ViewLayoutFactory.Normalize(new PlaylistViewLayout { Columns = preset.Columns ?? [] }).Columns;
        }

        settings.ColumnPresets = settings.ColumnPresets
            .Where(p => !string.IsNullOrWhiteSpace(p.Name))
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        return settings;
    }

    private void EnsureCacheDirectory(AppSettings settings)
    {
        var desired = settings.CacheDirectory;
        if (string.Equals(desired, Volatile.Read(ref _verifiedCacheDirectory), StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(desired))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(desired);
            Volatile.Write(ref _verifiedCacheDirectory, desired);
        }
        catch (Exception ex)
        {
            _logger.Warn($"Configured cache directory is unavailable ({desired}): {ex.Message}. Falling back to default.");
            settings.CacheDirectory = _paths.DefaultCacheDirectory;
            Directory.CreateDirectory(settings.CacheDirectory);
            Volatile.Write(ref _verifiedCacheDirectory, settings.CacheDirectory);
        }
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
