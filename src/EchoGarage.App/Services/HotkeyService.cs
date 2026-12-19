using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using EchoGarage.App.ViewModels;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App.Services;

/// <summary>
/// Applies the playback hotkeys from <see cref="AppSettings.Hotkeys"/>.
/// Local bindings are matched in the main window's PreviewKeyDown; global bindings are
/// registered with Win32 <c>RegisterHotKey</c> and dispatched from WM_HOTKEY, so they also
/// fire while another application has focus. Registration failures (another program already
/// owns the combination) are logged and skipped instead of crashing.
/// </summary>
public sealed class HotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const int ModAlt = 0x0001;
    private const int ModControl = 0x0002;
    private const int ModShift = 0x0004;
    private const int ModWin = 0x0008;
    private const int ModNoRepeat = 0x4000;

    /// <summary>Private id range for WM_HOTKEY; ids only need to be unique per window.</summary>
    private const int FirstGlobalId = 0xE900;

    /// <summary>
    /// 标点与特殊键的规范名 → WPF Key。WPF 的 Key 枚举名（Back / OemSemicolon / OemPlus / …）与
    /// <see cref="HotkeyGesture"/> 的规范名不同，不能依赖 <c>Enum.TryParse</c>。
    /// </summary>
    private static readonly Dictionary<string, Key> PunctuationKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Backspace"] = Key.Back,
        ["Semicolon"] = Key.OemSemicolon,
        ["Equals"] = Key.OemPlus,
        ["Comma"] = Key.OemComma,
        ["Minus"] = Key.OemMinus,
        ["Period"] = Key.OemPeriod,
        ["Slash"] = Key.OemQuestion,
        ["Tilde"] = Key.OemTilde,
        ["OpenBracket"] = Key.OemOpenBrackets,
        ["Backslash"] = Key.OemPipe,
        ["CloseBracket"] = Key.OemCloseBrackets,
        ["Quote"] = Key.OemQuotes,
        ["Oem8"] = Key.Oem8,
        ["Oem102"] = Key.Oem102
    };

    private readonly MainViewModel _vm;
    private readonly IAppLogger _logger;
    private readonly List<LocalBinding> _local = [];
    private readonly List<GlobalBinding> _global = [];
    private volatile LocalBinding[] _localSnapshot = [];
    private volatile GlobalBinding[] _globalSnapshot = [];
    private HwndSource? _source;
    private Window? _window;
    private int _nextGlobalId = FirstGlobalId;
    private bool _disposed;
    private bool _mediaHookAcquired;

    public HotkeyService(MainViewModel vm, IAppLogger logger)
    {
        _vm = vm;
        _logger = logger;
    }

    /// <summary>Reads the settings and registers everything. Safe to call again via <see cref="Reload"/>.</summary>
    public void Initialize(Window window)
    {
        _window = window;
        Reload();
    }

    /// <summary>Re-reads settings after the user edited the hotkey table.</summary>
    public void Reload()
    {
        if (_disposed || _window is null)
        {
            return;
        }

        UnregisterGlobal();
        _local.Clear();
        _global.Clear();
        _nextGlobalId = FirstGlobalId;

        foreach (var binding in _vm.Settings.Hotkeys)
        {
            if (!HotkeyGesture.TryParse(binding.Gesture, out var gesture) || gesture is null)
            {
                _logger.Warn($"Hotkey skipped (invalid gesture): {binding.Gesture}");
                continue;
            }

            AddBinding(binding, gesture);
        }

        // Conversion presets carry their own shortcut instead of using the playback hotkey table.
        foreach (var preset in _vm.Settings.ConversionPresets)
        {
            if (string.IsNullOrWhiteSpace(preset.Hotkey))
            {
                continue;
            }

            if (!HotkeyGesture.TryParse(preset.Hotkey, out var gesture) || gesture is null)
            {
                _logger.Warn($"Conversion hotkey skipped (invalid gesture): {preset.Hotkey}");
                continue;
            }

            AddBinding(new HotkeyBinding
            {
                Action = HotkeyAction.ConvertPreset,
                Gesture = gesture.ToString(),
                Global = preset.HotkeyGlobal,
                PresetId = preset.Id
            }, gesture);
        }

        // 发布只读数组快照，供独立 Win32 媒体键钩子线程无锁读取（不与 UI 线程 Reload 竞态）。
        _localSnapshot = _local.ToArray();
        _globalSnapshot = _global.ToArray();

        // Media keys are invisible to WPF and RegisterHotKey; the low-level hook handles them.
        UpdateMediaHook();

        if (_global.Count == 0)
        {
            _logger.Info($"Hotkeys loaded: local={_local.Count} global=0");
            return;
        }

        var handle = new WindowInteropHelper(_window).Handle;
        if (handle == IntPtr.Zero)
        {
            _logger.Warn("Global hotkeys were not registered: window handle is not available yet.");
            return;
        }

        if (_source is null)
        {
            _source = HwndSource.FromHwnd(handle);
            _source?.AddHook(WndProc);
        }

        var registered = 0;
        foreach (var entry in _global)
        {
            if (HotkeyGesture.IsMediaGesture(entry.Gesture))
            {
                continue;
            }

            var key = ToWpfKey(entry.Gesture.Key);
            var virtualKey = key is null ? 0 : KeyInterop.VirtualKeyFromKey(key.Value);
            if (virtualKey == 0)
            {
                _logger.Warn($"Global hotkey skipped (unsupported key): {entry.Gesture}");
                continue;
            }

            var modifiers = ToWin32Modifiers(entry.Gesture.Modifiers) | ModNoRepeat;
            if (RegisterHotKey(handle, entry.Id, (uint)modifiers, (uint)virtualKey))
            {
                registered++;
            }
            else
            {
                _logger.Warn($"Global hotkey registration failed (already in use?): {entry.Gesture}");
            }
        }

        var mediaGlobal = _global.Count(entry => HotkeyGesture.IsMediaGesture(entry.Gesture));
        _logger.Info(
            $"Hotkeys loaded: local={_local.Count} global={registered}/{_global.Count - mediaGlobal} media={mediaGlobal}");
    }

    /// <summary>
    /// Media keys never reach WPF key events or <c>RegisterHotKey</c>, and the standard media
    /// keys must work without being configured, so the low-level hook stays installed for the
    /// lifetime of the service. The settings capture button acquires the hook independently
    /// while it records a gesture.
    /// </summary>
    private void UpdateMediaHook()
    {
        if (_mediaHookAcquired)
        {
            return;
        }

        MediaKeyHookService.MediaKeyDown += OnMediaKeyDown;
        MediaKeyHookService.AddRef();
        _mediaHookAcquired = true;
        if (MediaKeyHookService.IsInstalled)
        {
            _logger.Info("Media key hook installed.");
        }
        else
        {
            _logger.Warn("Media key hook installation failed; media keys will not work.");
        }
    }

    private void OnMediaKeyDown(object? sender, MediaKeyHookEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        // An explicitly configured media gesture always takes precedence over the built-in
        // media-key action. A local binding only fires while one of our windows has focus;
        // when it does not apply the key is left to the system instead of falling back to the
        // default action, so an explicit choice stays predictable.
        var binding = FindMediaBinding(e, out var explicitlyConfigured);
        if (explicitlyConfigured)
        {
            if (binding is null)
            {
                return;
            }

            e.Handled = true;
            DispatchToUi(() => Execute(binding));
            return;
        }

        var gesture = new HotkeyGesture(e.Modifiers, e.KeyName);
        if (HotkeyDefaults.ResolveMediaAction(gesture) is not { } action)
        {
            return;
        }

        // Default media keys respond while this app has an active playback session (playing or
        // paused) or while one of its windows is in the foreground. In the background with no
        // session they are passed through so the system / other players keep working.
        var hasActiveSession = _vm.CurrentRow is not null;
        if (!hasActiveSession && !ForegroundWindowHelper.IsOwnProcessForeground())
        {
            return;
        }

        e.Handled = true;
        _logger.Info($"Media key default action: {gesture} -> {action}");

        if (action is HotkeyAction.Next or HotkeyAction.Previous && !hasActiveSession)
        {
            // Nothing is loaded yet: treat "next/previous" as "start playing" so the media
            // key does something useful instead of only swallowing the key.
            DispatchToUi(() => Await(_vm.PlayPauseCommand.ExecuteAsync(null)));
            return;
        }

        DispatchToUi(() => Execute(new HotkeyBinding { Action = action, Gesture = gesture.ToString() }));
    }

    /// <summary>
    /// Never execute UI work inside the hook callback: blocking it makes Windows drop the hook.
    /// Queue the action on the dispatcher instead; drop it silently if the dispatcher is shutting down.
    /// </summary>
    private static void DispatchToUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        dispatcher.BeginInvoke(action);
    }

    /// <summary>
    /// Finds the user-configured binding for a media key. <paramref name="configured"/> is true
    /// when the key was configured at all, even if the local binding does not apply right now.
    /// </summary>
    private HotkeyBinding? FindMediaBinding(MediaKeyHookEventArgs e, out bool configured)
    {
        configured = false;
        foreach (var entry in _globalSnapshot)
        {
            if (MatchesMediaGesture(entry.Gesture, e))
            {
                configured = true;
                return entry.Binding;
            }
        }

        var foreground = ForegroundWindowHelper.IsOwnProcessForeground();
        foreach (var entry in _localSnapshot)
        {
            if (!MatchesMediaGesture(entry.Gesture, e))
            {
                continue;
            }

            configured = true;
            return foreground ? entry.Binding : null;
        }

        return null;
    }

    private static bool MatchesMediaGesture(HotkeyGesture gesture, MediaKeyHookEventArgs e) =>
        gesture.Modifiers == e.Modifiers &&
        string.Equals(gesture.Key, e.KeyName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Matches a key press against the local bindings. Plain and Shift-only keys are ignored
    /// while a text input control has focus so typing in search/edit boxes is not stolen.
    /// </summary>
    public bool TryHandleLocal(KeyEventArgs e)
    {
        if (_disposed || _local.Count == 0)
        {
            return false;
        }

        var key = NormalizeKey(e);
        var modifiers = ToHotkeyModifiers(Keyboard.Modifiers);
        var focused = Keyboard.FocusedElement as DependencyObject;
        var isTextInput = focused is TextBoxBase or PasswordBox ||
                          (focused is FrameworkElement element && element.TemplatedParent is TextBoxBase or PasswordBox);

        foreach (var entry in _local)
        {
            // Media keys never reach WPF key events; they are matched by the low-level hook.
            if (HotkeyGesture.IsMediaGesture(entry.Gesture))
            {
                continue;
            }

            if (entry.Gesture.Modifiers != modifiers || !MatchesKey(entry.Gesture.Key, key))
            {
                continue;
            }

            if (isTextInput && modifiers is HotkeyModifiers.None or HotkeyModifiers.Shift)
            {
                continue;
            }

            Execute(entry.Binding);
            return true;
        }

        return false;
    }

    internal static Key NormalizeKey(KeyEventArgs e) => e.Key switch
    {
        Key.System => e.SystemKey,
        Key.ImeProcessed => e.ImeProcessedKey,
        Key.DeadCharProcessed => e.DeadCharProcessedKey,
        _ => e.Key
    };

    private void AddBinding(HotkeyBinding binding, HotkeyGesture gesture)
    {
        if (binding.Global)
        {
            _global.Add(new GlobalBinding(binding, gesture, _nextGlobalId++));
        }
        else
        {
            _local.Add(new LocalBinding(binding, gesture));
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmHotkey)
        {
            return IntPtr.Zero;
        }

        var id = wParam.ToInt32();
        foreach (var entry in _global)
        {
            if (entry.Id != id)
            {
                continue;
            }

            Execute(entry.Binding);
            handled = true;
            break;
        }

        return IntPtr.Zero;
    }

    private void Execute(HotkeyBinding binding)
    {
        switch (binding.Action)
        {
            case HotkeyAction.PlayPause:
                Await(_vm.PlayPauseCommand.ExecuteAsync(null));
                break;
            case HotkeyAction.Next:
                Await(_vm.PlayNextCommand.ExecuteAsync(null));
                break;
            case HotkeyAction.Previous:
                Await(_vm.PlayPreviousCommand.ExecuteAsync(null));
                break;
            case HotkeyAction.Stop:
                _vm.StopCommand.Execute(null);
                break;
            case HotkeyAction.Mute:
                _vm.ToggleMuteCommand.Execute(null);
                break;
            case HotkeyAction.VolumeUp:
                _vm.AdjustVolume(1);
                break;
            case HotkeyAction.VolumeDown:
                _vm.AdjustVolume(-1);
                break;
            case HotkeyAction.OpenSearch:
                _vm.OpenAdvancedSearchCommand.Execute(null);
                break;
            case HotkeyAction.OpenTagProperties:
                if (_vm.SelectedRow is { } row)
                {
                    Await(_vm.EditTagsCommand.ExecuteAsync(row));
                }
                break;
            case HotkeyAction.ConvertPreset:
                _vm.RequestConversionPreset(binding.PresetId);
                break;
        }
    }

    private void Await(Task task) => _ = AwaitAsync(task);

    private async Task AwaitAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            _logger.Error("Hotkey action failed", ex);
        }
    }

    private void UnregisterGlobal()
    {
        if (_window is not null && _global.Count > 0)
        {
            var handle = new WindowInteropHelper(_window).Handle;
            if (handle != IntPtr.Zero)
            {
                foreach (var entry in _global)
                {
                    UnregisterHotKey(handle, entry.Id);
                }
            }
        }

        _global.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        UnregisterGlobal();
        if (_mediaHookAcquired)
        {
            MediaKeyHookService.MediaKeyDown -= OnMediaKeyDown;
            MediaKeyHookService.Release();
            _mediaHookAcquired = false;
        }

        if (_source is not null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }

        _local.Clear();
        _window = null;
    }

    private static bool MatchesKey(string canonicalName, Key key) =>
        ToWpfKey(canonicalName) == key;

    internal static Key? ToWpfKey(string name)
    {
        if (name.Length == 1)
        {
            if (name[0] is >= 'A' and <= 'Z')
            {
                return Key.A + (name[0] - 'A');
            }

            if (name[0] is >= '0' and <= '9')
            {
                return Key.D0 + (name[0] - '0');
            }

            return null;
        }

        if (PunctuationKeys.TryGetValue(name, out var punctuation))
        {
            return punctuation;
        }

        return Enum.TryParse<Key>(name, ignoreCase: true, out var key) ? key : null;
    }

    private static HotkeyModifiers ToHotkeyModifiers(ModifierKeys modifiers)
    {
        var result = HotkeyModifiers.None;
        if (modifiers.HasFlag(ModifierKeys.Control))
        {
            result |= HotkeyModifiers.Control;
        }

        if (modifiers.HasFlag(ModifierKeys.Alt))
        {
            result |= HotkeyModifiers.Alt;
        }

        if (modifiers.HasFlag(ModifierKeys.Shift))
        {
            result |= HotkeyModifiers.Shift;
        }

        if (modifiers.HasFlag(ModifierKeys.Windows))
        {
            result |= HotkeyModifiers.Windows;
        }

        return result;
    }

    private static int ToWin32Modifiers(HotkeyModifiers modifiers)
    {
        var result = 0;
        if (modifiers.HasFlag(HotkeyModifiers.Control))
        {
            result |= ModControl;
        }

        if (modifiers.HasFlag(HotkeyModifiers.Alt))
        {
            result |= ModAlt;
        }

        if (modifiers.HasFlag(HotkeyModifiers.Shift))
        {
            result |= ModShift;
        }

        if (modifiers.HasFlag(HotkeyModifiers.Windows))
        {
            result |= ModWin;
        }

        return result;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private sealed record LocalBinding(HotkeyBinding Binding, HotkeyGesture Gesture);

    private sealed record GlobalBinding(HotkeyBinding Binding, HotkeyGesture Gesture, int Id);
}
