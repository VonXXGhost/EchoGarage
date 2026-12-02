using System.Runtime.InteropServices;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;

namespace EchoGarage.Infrastructure.Windows;

/// <summary>
/// 纯 WinRT COM 互操作实现的 Windows 系统媒体传输控制（SMTC）服务，不依赖额外 NuGet 包。
/// 发布播放状态、曲目信息与封面缩略图到 Windows 媒体浮层，并转发 Play/Pause/Stop/Next/Previous 命令。
/// </summary>
public sealed class WindowsSmtcService : ISystemMediaControls
{
    private const string RuntimeClassSmtc = "Windows.Media.SystemMediaTransportControls";
    private const string RuntimeClassUri = "Windows.Foundation.Uri";
    private const string RuntimeClassStreamRef = "Windows.Storage.Streams.RandomAccessStreamReference";

    private static readonly Guid IidIUnknown = new("00000000-0000-0000-c000-000000000046");
    private static readonly Guid IidIAgileObject = new("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90");
    private static readonly Guid IidSmtcInterop = new("ddb0472d-c911-4a1f-86d9-dc3d71a95f5a");
    private static readonly Guid IidSmtc = new("99fa3ff4-1742-42a6-902e-087d41f965ec");
    private static readonly Guid IidDisplayUpdater = new("8abbc53e-fa55-4ecf-ad8e-c984e5dd1550");
    private static readonly Guid IidMusicProps = new("6bbf0c59-d0a0-4d26-92a0-f978e1d18e7b");
    private static readonly Guid IidMusicProps2 = new("00368462-97d3-44b9-b00f-008afcefaf18");
    private static readonly Guid IidButtonPressedEventArgs = new("b7f47116-a56f-4dc8-9e11-92031f4a87c2");
    private static readonly Guid IidButtonPressedHandler = new("0557e996-7b23-5bae-aa81-ea0d671143a4");
    private static readonly Guid IidUriFactory = new("44a9796f-723e-4fdf-a218-033e75b0c084");
    private static readonly Guid IidStreamRefStatics = new("857309dc-3fbf-4e7d-986f-ef3b1a07a964");

    private const int MediaPlaybackTypeMusic = 1;
    private const int MediaPlaybackStatusClosed = 0;
    private const int MediaPlaybackStatusChanging = 1;
    private const int MediaPlaybackStatusStopped = 2;
    private const int MediaPlaybackStatusPlaying = 3;
    private const int MediaPlaybackStatusPaused = 4;

    private readonly object _gate = new();
    private readonly IAppLogger? _logger;

    private IntPtr _smtc;
    private long _buttonToken;
    private ButtonPressedHandler? _buttonHandler;
    private bool _warnedFailure;
    private volatile bool _disposed;

    public WindowsSmtcService(IAppLogger? logger = null)
    {
        _logger = logger;
    }

    public event EventHandler<SystemMediaCommand>? CommandReceived;

    public void AttachWindow(nint windowHandle)
    {
        if (_disposed || windowHandle == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            DetachCore();

            IntPtr interop = IntPtr.Zero;
            IntPtr smtc = IntPtr.Zero;
            ButtonPressedHandler? handler = null;
            try
            {
                interop = GetActivationFactory(RuntimeClassSmtc, IidSmtcInterop);
                var smtcIid = IidSmtc;
                var getForWindow = GetVtableDelegate<GetForWindowDelegate>(interop, 6);
                ThrowIfFailed(getForWindow(interop, windowHandle, ref smtcIid, out smtc), "GetForWindow");
                if (smtc == IntPtr.Zero)
                {
                    return;
                }

                var putIsEnabled = GetVtableDelegate<PutBoolDelegate>(smtc, 11);
                ThrowIfFailed(putIsEnabled(smtc, true), "put_IsEnabled");

                var putIsStopEnabled = GetVtableDelegate<PutBoolDelegate>(smtc, 15);
                ThrowIfFailed(putIsStopEnabled(smtc, true), "put_IsStopEnabled");

                handler = new ButtonPressedHandler(OnButtonPressed);
                var addButtonPressed = GetVtableDelegate<AddButtonPressedDelegate>(smtc, 32);
                ThrowIfFailed(addButtonPressed(smtc, handler.ComObjectPtr, out var token), "add_ButtonPressed");

                _smtc = smtc;
                _buttonToken = token;
                _buttonHandler = handler;
                smtc = IntPtr.Zero;
                handler = null;
            }
            catch (Exception ex)
            {
                WarnOnce($"Windows SMTC initialization failed: {ex.Message}");
            }
            finally
            {
                handler?.Dispose();
                ReleaseCom(ref smtc);
                ReleaseCom(ref interop);
            }
        }
    }

    public void UpdatePlaybackState(AudioPlaybackState state, bool canPlay, bool canPause, bool canNext, bool canPrevious)
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed || _smtc == IntPtr.Zero)
            {
                return;
            }

            try
            {
                var status = state switch
                {
                    AudioPlaybackState.Playing => MediaPlaybackStatusPlaying,
                    AudioPlaybackState.Paused => MediaPlaybackStatusPaused,
                    AudioPlaybackState.Loading => MediaPlaybackStatusChanging,
                    AudioPlaybackState.Stopped => MediaPlaybackStatusStopped,
                    _ => MediaPlaybackStatusClosed
                };

                ThrowIfFailed(GetVtableDelegate<PutIntDelegate>(_smtc, 7)(_smtc, status), "put_PlaybackStatus");
                ThrowIfFailed(GetVtableDelegate<PutBoolDelegate>(_smtc, 13)(_smtc, canPlay), "put_IsPlayEnabled");
                ThrowIfFailed(GetVtableDelegate<PutBoolDelegate>(_smtc, 15)(_smtc, state != AudioPlaybackState.Stopped), "put_IsStopEnabled");
                ThrowIfFailed(GetVtableDelegate<PutBoolDelegate>(_smtc, 17)(_smtc, canPause), "put_IsPauseEnabled");
                ThrowIfFailed(GetVtableDelegate<PutBoolDelegate>(_smtc, 25)(_smtc, canPrevious), "put_IsPreviousEnabled");
                ThrowIfFailed(GetVtableDelegate<PutBoolDelegate>(_smtc, 27)(_smtc, canNext), "put_IsNextEnabled");
            }
            catch (Exception ex)
            {
                WarnOnce($"Windows SMTC playback state update failed: {ex.Message}");
            }
        }
    }

    public void UpdateMetadata(string? title, string? artist, string? album, string? thumbnailFilePath)
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed || _smtc == IntPtr.Zero)
            {
                return;
            }

            IntPtr updater = IntPtr.Zero;
            IntPtr musicProps = IntPtr.Zero;
            IntPtr musicProps2 = IntPtr.Zero;
            IntPtr streamRef = IntPtr.Zero;
            try
            {
                ThrowIfFailed(GetVtableDelegate<GetPtrDelegate>(_smtc, 8)(_smtc, out updater), "get_DisplayUpdater");
                if (updater == IntPtr.Zero)
                {
                    return;
                }

                ThrowIfFailed(GetVtableDelegate<PutIntDelegate>(updater, 7)(updater, MediaPlaybackTypeMusic), "put_Type");
                ThrowIfFailed(GetVtableDelegate<GetPtrDelegate>(updater, 12)(updater, out musicProps), "get_MusicProperties");
                if (musicProps != IntPtr.Zero)
                {
                    SetHStringProperty(musicProps, 7, title, "put_Title");
                    SetHStringProperty(musicProps, 11, artist, "put_Artist");

                    var iidProps2 = IidMusicProps2;
                    if (Marshal.QueryInterface(musicProps, in iidProps2, out musicProps2) == 0 && musicProps2 != IntPtr.Zero)
                    {
                        SetHStringProperty(musicProps2, 7, album, "put_AlbumTitle");
                    }
                }

                streamRef = TryCreateThumbnailStreamReference(thumbnailFilePath);
                ThrowIfFailed(GetVtableDelegate<PutPtrDelegate>(updater, 11)(updater, streamRef), "put_Thumbnail");
                ThrowIfFailed(GetVtableDelegate<CallVoidDelegate>(updater, 17)(updater), "Update");
            }
            catch (Exception ex)
            {
                WarnOnce($"Windows SMTC metadata update failed: {ex.Message}");
            }
            finally
            {
                ReleaseCom(ref streamRef);
                ReleaseCom(ref musicProps2);
                ReleaseCom(ref musicProps);
                ReleaseCom(ref updater);
            }
        }
    }

    public void ClearMetadata()
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed || _smtc == IntPtr.Zero)
            {
                return;
            }

            IntPtr updater = IntPtr.Zero;
            try
            {
                ThrowIfFailed(GetVtableDelegate<GetPtrDelegate>(_smtc, 8)(_smtc, out updater), "get_DisplayUpdater");
                if (updater == IntPtr.Zero)
                {
                    return;
                }

                ThrowIfFailed(GetVtableDelegate<CallVoidDelegate>(updater, 16)(updater), "ClearAll");
                ThrowIfFailed(GetVtableDelegate<CallVoidDelegate>(updater, 17)(updater), "Update");
            }
            catch (Exception ex)
            {
                WarnOnce($"Windows SMTC clear metadata failed: {ex.Message}");
            }
            finally
            {
                ReleaseCom(ref updater);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DetachCore();
        }
    }

    private void DetachCore()
    {
        var smtc = _smtc;
        var token = _buttonToken;
        var handler = _buttonHandler;
        _smtc = IntPtr.Zero;
        _buttonToken = 0;
        _buttonHandler = null;

        if (smtc != IntPtr.Zero)
        {
            if (token != 0)
            {
                try
                {
                    _ = GetVtableDelegate<RemoveButtonPressedDelegate>(smtc, 33)(smtc, token);
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }

            try
            {
                _ = GetVtableDelegate<PutBoolDelegate>(smtc, 11)(smtc, false);
            }
            catch
            {
                // Best-effort cleanup.
            }

            ReleaseCom(ref smtc);
        }

        handler?.Dispose();
    }

    private void OnButtonPressed(int button)
    {
        if (_disposed)
        {
            return;
        }

        SystemMediaCommand? command = button switch
        {
            0 => SystemMediaCommand.Play,
            1 => SystemMediaCommand.Pause,
            2 => SystemMediaCommand.Stop,
            6 => SystemMediaCommand.Next,
            7 => SystemMediaCommand.Previous,
            _ => null
        };

        if (command is { } mapped)
        {
            CommandReceived?.Invoke(this, mapped);
        }
    }

    private static IntPtr TryCreateThumbnailStreamReference(string? thumbnailFilePath)
    {
        if (string.IsNullOrWhiteSpace(thumbnailFilePath) || !File.Exists(thumbnailFilePath))
        {
            return IntPtr.Zero;
        }

        IntPtr uriFactory = IntPtr.Zero;
        IntPtr uri = IntPtr.Zero;
        IntPtr streamStatics = IntPtr.Zero;
        IntPtr uriHString = IntPtr.Zero;
        try
        {
            var absoluteUri = new Uri(Path.GetFullPath(thumbnailFilePath)).AbsoluteUri;
            uriHString = CreateHString(absoluteUri);
            uriFactory = GetActivationFactory(RuntimeClassUri, IidUriFactory);
            ThrowIfFailed(
                GetVtableDelegate<CreateUriDelegate>(uriFactory, 6)(uriFactory, uriHString, out uri),
                "CreateUri");

            streamStatics = GetActivationFactory(RuntimeClassStreamRef, IidStreamRefStatics);
            ThrowIfFailed(
                GetVtableDelegate<CreateFromUriDelegate>(streamStatics, 7)(streamStatics, uri, out var streamRef),
                "CreateFromUri");
            return streamRef;
        }
        catch
        {
            return IntPtr.Zero;
        }
        finally
        {
            ReleaseCom(ref streamStatics);
            ReleaseCom(ref uri);
            ReleaseCom(ref uriFactory);
            DeleteHString(uriHString);
        }
    }

    private static void SetHStringProperty(IntPtr target, int slot, string? value, string operation)
    {
        var hstring = CreateHString(value);
        try
        {
            ThrowIfFailed(GetVtableDelegate<PutPtrDelegate>(target, slot)(target, hstring), operation);
        }
        finally
        {
            DeleteHString(hstring);
        }
    }

    private static IntPtr GetActivationFactory(string runtimeClass, Guid iid)
    {
        var classId = CreateHString(runtimeClass);
        try
        {
            var requested = iid;
            ThrowIfFailed(RoGetActivationFactory(classId, ref requested, out var factory), $"RoGetActivationFactory({runtimeClass})");
            return factory;
        }
        finally
        {
            DeleteHString(classId);
        }
    }

    private static IntPtr CreateHString(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return IntPtr.Zero;
        }

        ThrowIfFailed(WindowsCreateString(text, text.Length, out var hstring), "WindowsCreateString");
        return hstring;
    }

    private static void DeleteHString(IntPtr hstring)
    {
        if (hstring != IntPtr.Zero)
        {
            _ = WindowsDeleteString(hstring);
        }
    }

    private static TDelegate GetVtableDelegate<TDelegate>(IntPtr comPtr, int slot) where TDelegate : Delegate
    {
        var vtable = Marshal.ReadIntPtr(comPtr);
        var functionPtr = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(functionPtr);
    }

    private static void ReleaseCom(ref IntPtr comPtr)
    {
        if (comPtr != IntPtr.Zero)
        {
            Marshal.Release(comPtr);
            comPtr = IntPtr.Zero;
        }
    }

    private static void ThrowIfFailed(int hr, string operation)
    {
        if (hr < 0)
        {
            Marshal.ThrowExceptionForHR(hr);
            throw new COMException($"{operation} failed (0x{hr:X8})", hr);
        }
    }

    private void WarnOnce(string message)
    {
        if (_warnedFailure)
        {
            return;
        }

        _warnedFailure = true;
        _logger?.Warn(message);
    }

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsCreateString(
        [MarshalAs(UnmanagedType.LPWStr)] string sourceString,
        int length,
        out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(
        IntPtr activatableClassId,
        ref Guid iid,
        out IntPtr factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetForWindowDelegate(IntPtr thisPtr, IntPtr appWindow, ref Guid riid, out IntPtr controls);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PutBoolDelegate(IntPtr thisPtr, [MarshalAs(UnmanagedType.I1)] bool value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PutIntDelegate(IntPtr thisPtr, int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PutPtrDelegate(IntPtr thisPtr, IntPtr value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPtrDelegate(IntPtr thisPtr, out IntPtr value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetIntDelegate(IntPtr thisPtr, out int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CallVoidDelegate(IntPtr thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AddButtonPressedDelegate(IntPtr thisPtr, IntPtr handler, out long token);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RemoveButtonPressedDelegate(IntPtr thisPtr, long token);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateUriDelegate(IntPtr thisPtr, IntPtr uriHString, out IntPtr instance);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateFromUriDelegate(IntPtr thisPtr, IntPtr uriPtr, out IntPtr instance);

    /// <summary>
    /// 纯托管构造的 <c>ITypedEventHandler&lt;SystemMediaTransportControls, SystemMediaTransportControlsButtonPressedEventArgs&gt;</c>
    /// 非托管 vtable 包装，支持 <c>IUnknown</c> / <c>IAgileObject</c>，生命周期跟随 COM 引用计数释放。
    /// </summary>
    private sealed class ButtonPressedHandler : IDisposable
    {
        private const int ENoInterface = unchecked((int)0x80004002);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int QueryInterfaceDelegate(IntPtr thisPtr, ref Guid riid, out IntPtr ppvObject);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate uint AddRefDelegate(IntPtr thisPtr);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate uint ReleaseDelegate(IntPtr thisPtr);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int InvokeDelegate(IntPtr thisPtr, IntPtr sender, IntPtr args);

        private readonly QueryInterfaceDelegate _qi;
        private readonly AddRefDelegate _addRef;
        private readonly ReleaseDelegate _release;
        private readonly InvokeDelegate _invoke;

        private Action<int>? _callback;
        private GCHandle _selfHandle;
        private IntPtr _vtablePtr;
        private IntPtr _comObjectPtr;
        private int _refCount = 1;
        private int _ownerReleased;
        private int _freed;

        public ButtonPressedHandler(Action<int> callback)
        {
            _callback = callback;
            _qi = QueryInterface;
            _addRef = AddRef;
            _release = Release;
            _invoke = Invoke;

            _selfHandle = GCHandle.Alloc(this);
            _vtablePtr = Marshal.AllocHGlobal(IntPtr.Size * 4);
            Marshal.WriteIntPtr(_vtablePtr, 0 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_qi));
            Marshal.WriteIntPtr(_vtablePtr, 1 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_addRef));
            Marshal.WriteIntPtr(_vtablePtr, 2 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_release));
            Marshal.WriteIntPtr(_vtablePtr, 3 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_invoke));

            _comObjectPtr = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(_comObjectPtr, 0, _vtablePtr);
        }

        public IntPtr ComObjectPtr => _comObjectPtr;

        public void Dispose()
        {
            Volatile.Write(ref _callback, null);
            if (Interlocked.Exchange(ref _ownerReleased, 1) == 0)
            {
                _ = Release(_comObjectPtr);
            }
        }

        private int QueryInterface(IntPtr thisPtr, ref Guid riid, out IntPtr ppvObject)
        {
            if (riid == IidIUnknown || riid == IidButtonPressedHandler || riid == IidIAgileObject)
            {
                Interlocked.Increment(ref _refCount);
                ppvObject = thisPtr;
                return 0;
            }

            ppvObject = IntPtr.Zero;
            return ENoInterface;
        }

        private uint AddRef(IntPtr thisPtr) => (uint)Interlocked.Increment(ref _refCount);

        private uint Release(IntPtr thisPtr)
        {
            var remaining = Interlocked.Decrement(ref _refCount);
            if (remaining <= 0)
            {
                FreeNative();
                return 0;
            }

            return (uint)remaining;
        }

        private int Invoke(IntPtr thisPtr, IntPtr sender, IntPtr args)
        {
            try
            {
                var callback = Volatile.Read(ref _callback);
                if (callback is not null && args != IntPtr.Zero)
                {
                    var getButton = GetVtableDelegate<GetIntDelegate>(args, 6);
                    if (getButton(args, out var button) >= 0)
                    {
                        callback(button);
                    }
                }
            }
            catch
            {
                // Never allow managed exceptions to cross the WinRT COM boundary.
            }

            return 0;
        }

        private void FreeNative()
        {
            if (Interlocked.Exchange(ref _freed, 1) != 0)
            {
                return;
            }

            if (_comObjectPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_comObjectPtr);
                _comObjectPtr = IntPtr.Zero;
            }

            if (_vtablePtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_vtablePtr);
                _vtablePtr = IntPtr.Zero;
            }

            if (_selfHandle.IsAllocated)
            {
                _selfHandle.Free();
            }
        }
    }
}
