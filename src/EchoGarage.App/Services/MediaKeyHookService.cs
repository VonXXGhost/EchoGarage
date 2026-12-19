using System.Diagnostics;
using System.Runtime.InteropServices;
using EchoGarage.Core.Models;

namespace EchoGarage.App.Services;

/// <summary>Media key pressed notification raised by <see cref="MediaKeyHookService"/>.</summary>
internal sealed class MediaKeyHookEventArgs : EventArgs
{
    public MediaKeyHookEventArgs(int virtualKey, string keyName, HotkeyModifiers modifiers)
    {
        VirtualKey = virtualKey;
        KeyName = keyName;
        Modifiers = modifiers;
    }

    public int VirtualKey { get; }

    public string KeyName { get; }

    public HotkeyModifiers Modifiers { get; }

    /// <summary>Set to true to swallow the key so the foreground application never sees it.</summary>
    public bool Handled { get; set; }
}

/// <summary>
/// Process-wide WH_KEYBOARD_LL (low-level keyboard) hook for multimedia / volume keys.
/// WPF's <c>PreviewKeyDown</c> and Win32 <c>RegisterHotKey</c> never see VK_MEDIA_* /
/// VK_VOLUME_* presses, so these keys are intercepted here instead.
/// <para>
/// The hook is reference counted: <see cref="HotkeyService"/> keeps it installed while a
/// media-key binding exists, and a capturing control adds a second reference while the user
/// records a gesture. Installation and removal must happen on the UI thread; the callback is
/// invoked on that same thread. Long-running work must not run inside the callback (Windows
/// silently removes hooks that block too long), so subscribers dispatch their actions.
/// </para>
/// </summary>
internal static class MediaKeyHookService
{
    private const int WhKeyboardLl = 13;
    private const int WmQuit = 0x0012;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;

    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkAlt = 0x12;
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;

    private static readonly object Gate = new();
    private static readonly LowLevelKeyboardProc HookProc = HookCallback;
    private static readonly HashSet<int> SuppressedKeyUps = [];

    private static IntPtr _hookHandle;
    private static uint _hookThreadId;
    private static Thread? _hookThread;
    private static int _refCount;
    private static Action<string, HotkeyModifiers>? _captureHandler;
    private static EventHandler<MediaKeyHookEventArgs>? _mediaKeyDown;

    /// <summary>Raised on the dedicated hook thread when a media key is pressed and no capture is active.</summary>
    public static event EventHandler<MediaKeyHookEventArgs> MediaKeyDown
    {
        add => _mediaKeyDown += value;
        remove => _mediaKeyDown -= value;
    }

    /// <summary>True while the low-level hook is installed.</summary>
    public static bool IsInstalled => Volatile.Read(ref _hookHandle) != IntPtr.Zero;

    internal static int RefCount
    {
        get
        {
            lock (Gate)
            {
                return _refCount;
            }
        }
    }

    /// <summary>
    /// Routes media keys to <paramref name="handler"/> (suppressing them for every other
    /// application) and installs the hook if needed. Pair with <see cref="EndCapture"/>.
    /// </summary>
    public static void BeginCapture(Action<string, HotkeyModifiers> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (Gate)
        {
            var wasCapturing = _captureHandler is not null;
            Volatile.Write(ref _captureHandler, handler);
            if (!wasCapturing)
            {
                AddRefLocked();
            }
        }
    }

    /// <summary>Stops routing media keys to <paramref name="handler"/> and releases its hook reference.</summary>
    public static void EndCapture(Action<string, HotkeyModifiers> handler)
    {
        lock (Gate)
        {
            if (_captureHandler is null || !_captureHandler.Equals(handler))
            {
                return;
            }

            Volatile.Write(ref _captureHandler, null);
            ReleaseLocked();
        }
    }

    /// <summary>Keeps the hook installed; call once per logical owner and pair with <see cref="Release"/>.</summary>
    public static void AddRef()
    {
        lock (Gate)
        {
            AddRefLocked();
        }
    }

    /// <summary>Drops one hook reference; uninstalls the hook when the last one is gone.</summary>
    public static void Release()
    {
        lock (Gate)
        {
            ReleaseLocked();
        }
    }

    private static void AddRefLocked()
    {
        _refCount++;
        if (_refCount == 1)
        {
            Install();
        }
    }

    private static void ReleaseLocked()
    {
        if (_refCount == 0)
        {
            return;
        }

        _refCount--;
        if (_refCount == 0)
        {
            Uninstall();
        }
    }

    private static void Install()
    {
        if (_hookThread is { IsAlive: true } && Volatile.Read(ref _hookHandle) != IntPtr.Zero)
        {
            return;
        }

        // 将 WH_KEYBOARD_LL 安装到独立轻量 Win32 消息循环线程上：即使主 UI 线程正在做列表切换、
        // 弹窗或布局计算，系统级键盘钩子回调也能在微秒级返回，彻底避免全局按键卡顿或被系统摘钩。
        using var ready = new ManualResetEventSlim(false);
        var thread = new Thread(() => RunHookThread(ready))
        {
            IsBackground = true,
            Name = "EchoGarage.MediaKeyHook"
        };
        _hookThread = thread;
        thread.Start();
        ready.Wait(TimeSpan.FromSeconds(2));
    }

    private static void RunHookThread(ManualResetEventSlim ready)
    {
        var threadId = GetCurrentThreadId();
        // Force creation of the thread message queue before signaling ready so PostThreadMessage(WM_QUIT) always succeeds.
        _ = PeekMessage(out _, IntPtr.Zero, 0, 0, 0);

        var handle = SetWindowsHookEx(WhKeyboardLl, HookProc, GetModuleHandle(null), 0);
        Volatile.Write(ref _hookThreadId, threadId);
        Volatile.Write(ref _hookHandle, handle);
        ready.Set();

        if (handle == IntPtr.Zero)
        {
            Debug.WriteLine($"Media key hook installation failed (error {Marshal.GetLastWin32Error()}).");
            Volatile.Write(ref _hookThreadId, 0);
            return;
        }

        try
        {
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            var current = Interlocked.Exchange(ref _hookHandle, IntPtr.Zero);
            if (current != IntPtr.Zero && !UnhookWindowsHookEx(current))
            {
                Debug.WriteLine($"Media key hook removal failed (error {Marshal.GetLastWin32Error()}).");
            }

            SuppressedKeyUps.Clear();
            Volatile.Write(ref _hookThreadId, 0);
        }
    }

    private static void Uninstall()
    {
        var thread = _hookThread;
        var threadId = Volatile.Read(ref _hookThreadId);
        _hookThread = null;

        if (threadId != 0)
        {
            _ = PostThreadMessage(threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        }

        if (thread is { IsAlive: true } && !ReferenceEquals(Thread.CurrentThread, thread))
        {
            thread.Join(TimeSpan.FromMilliseconds(500));
        }
    }

    private static IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                var message = wParam.ToInt32();
                var virtualKey = Marshal.ReadInt32(lParam);

                if ((message is WmKeyDown or WmSysKeyDown) && HotkeyGesture.IsMediaVirtualKey(virtualKey))
                {
                    var keyName = HotkeyGesture.KeyNameFromVirtualKey(virtualKey)!;
                    var modifiers = ReadModifiers();
                    var capture = Volatile.Read(ref _captureHandler);
                    if (capture is not null)
                    {
                        SuppressedKeyUps.Add(virtualKey);
                        capture(keyName, modifiers);
                        return new IntPtr(1);
                    }

                    var args = new MediaKeyHookEventArgs(virtualKey, keyName, modifiers);
                    _mediaKeyDown?.Invoke(null, args);
                    if (args.Handled)
                    {
                        SuppressedKeyUps.Add(virtualKey);
                        return new IntPtr(1);
                    }
                }
                else if ((message is WmKeyUp or WmSysKeyUp) &&
                         HotkeyGesture.IsMediaVirtualKey(virtualKey) &&
                         SuppressedKeyUps.Remove(virtualKey))
                {
                    return new IntPtr(1);
                }
            }
            catch (Exception ex)
            {
                // The hook must never throw into user32; a throwing hook can wedge input.
                Debug.WriteLine($"Media key hook callback failed: {ex}");
            }
        }

        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static HotkeyModifiers ReadModifiers()
    {
        var modifiers = HotkeyModifiers.None;
        if (IsKeyDown(VkControl))
        {
            modifiers |= HotkeyModifiers.Control;
        }

        if (IsKeyDown(VkAlt))
        {
            modifiers |= HotkeyModifiers.Alt;
        }

        if (IsKeyDown(VkShift))
        {
            modifiers |= HotkeyModifiers.Shift;
        }

        if (IsKeyDown(VkLWin) || IsKeyDown(VkRWin))
        {
            modifiers |= HotkeyModifiers.Windows;
        }

        return modifiers;
    }

    private static bool IsKeyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }
}

/// <summary>Small helpers for deciding whether one of our windows currently owns the foreground.</summary>
internal static class ForegroundWindowHelper
{
    /// <summary>True when the foreground window belongs to the current process.</summary>
    public static bool IsOwnProcessForeground()
    {
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero)
        {
            return false;
        }

        GetWindowThreadProcessId(foreground, out var processId);
        return processId == (uint)Environment.ProcessId;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}
