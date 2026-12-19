using System.Runtime.CompilerServices;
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
    private static readonly Guid IidStreamRefStatics = new("857309dc-3fbf-4e7d-986f-ef3b1a07a964");
    private static readonly Guid IidRandomAccessStream = new("905a0fe1-bc53-11df-8c49-001e4fc686da");

    private const int MaxThumbnailBytes = 16 * 1024 * 1024;
    private const int BsosDefault = 0;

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
    private (AudioPlaybackState State, bool CanPlay, bool CanPause, bool CanNext, bool CanPrevious)? _lastPlaybackState;
    private (string? Title, string? Artist, string? Album, string? ThumbnailPath)? _lastMetadata;
    private long _metadataVersion;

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
                ThrowIfFailed(InvokeGetForWindow(interop, windowHandle, ref smtcIid, out smtc), "GetForWindow");
                if (smtc == IntPtr.Zero)
                {
                    return;
                }

                ThrowIfFailed(InvokePutBool(smtc, 11, true), "put_IsEnabled");
                ThrowIfFailed(InvokePutBool(smtc, 15, true), "put_IsStopEnabled");

                handler = new ButtonPressedHandler(OnButtonPressed);
                ThrowIfFailed(InvokeAddButtonPressed(smtc, handler.ComObjectPtr, out var token), "add_ButtonPressed");

                _smtc = smtc;
                _buttonToken = token;
                _buttonHandler = handler;
                _lastPlaybackState = null;
                _lastMetadata = null;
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

            var nextState = (state, canPlay, canPause, canNext, canPrevious);
            if (_lastPlaybackState == nextState)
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

                ThrowIfFailed(InvokePutInt(_smtc, 7, status), "put_PlaybackStatus");
                ThrowIfFailed(InvokePutBool(_smtc, 13, canPlay), "put_IsPlayEnabled");
                ThrowIfFailed(InvokePutBool(_smtc, 15, state != AudioPlaybackState.Stopped), "put_IsStopEnabled");
                ThrowIfFailed(InvokePutBool(_smtc, 17, canPause), "put_IsPauseEnabled");
                ThrowIfFailed(InvokePutBool(_smtc, 25, canPrevious), "put_IsPreviousEnabled");
                ThrowIfFailed(InvokePutBool(_smtc, 27, canNext), "put_IsNextEnabled");
                _lastPlaybackState = nextState;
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

        long version;
        lock (_gate)
        {
            if (_disposed || _smtc == IntPtr.Zero)
            {
                return;
            }

            var nextMeta = (Title: title, Artist: artist, Album: album, ThumbnailPath: thumbnailFilePath);
            if (_lastMetadata is { } prev &&
                string.Equals(prev.Title, nextMeta.Title, StringComparison.Ordinal) &&
                string.Equals(prev.Artist, nextMeta.Artist, StringComparison.Ordinal) &&
                string.Equals(prev.Album, nextMeta.Album, StringComparison.Ordinal) &&
                string.Equals(prev.ThumbnailPath, nextMeta.ThumbnailPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _lastMetadata = nextMeta;
            version = Interlocked.Increment(ref _metadataVersion);
        }

        // 把缩略图磁盘读取与 WinRT SMTC 更新移出调用线程（通常是 UI 线程），并按版本号丢弃已被新曲覆盖的旧推送。
        _ = Task.Run(() => ApplyMetadataBackground(version, title, artist, album, thumbnailFilePath));
    }

    private void ApplyMetadataBackground(long version, string? title, string? artist, string? album, string? thumbnailFilePath)
    {
        if (_disposed || version != Volatile.Read(ref _metadataVersion))
        {
            return;
        }

        byte[]? thumbnailBytes = null;
        if (!string.IsNullOrWhiteSpace(thumbnailFilePath))
        {
            try
            {
                if (File.Exists(thumbnailFilePath))
                {
                    thumbnailBytes = TryReadThumbnailBytes(thumbnailFilePath);
                }
            }
            catch
            {
                // Ignore transient thumbnail read failures.
            }
        }

        lock (_gate)
        {
            if (_disposed || _smtc == IntPtr.Zero || version != Volatile.Read(ref _metadataVersion))
            {
                return;
            }

            IntPtr updater = IntPtr.Zero;
            IntPtr musicProps = IntPtr.Zero;
            IntPtr musicProps2 = IntPtr.Zero;
            IntPtr streamRef = IntPtr.Zero;
            try
            {
                ThrowIfFailed(InvokeGetPtr(_smtc, 8, out updater), "get_DisplayUpdater");
                if (updater == IntPtr.Zero)
                {
                    return;
                }

                ThrowIfFailed(InvokePutInt(updater, 7, MediaPlaybackTypeMusic), "put_Type");
                ThrowIfFailed(InvokeGetPtr(updater, 12, out musicProps), "get_MusicProperties");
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

                streamRef = thumbnailBytes is { Length: > 0 }
                    ? TryCreateThumbnailStreamReferenceFromBytes(thumbnailBytes)
                    : IntPtr.Zero;
                ThrowIfFailed(InvokePutPtr(updater, 11, streamRef), "put_Thumbnail");
                ThrowIfFailed(InvokeCallVoid(updater, 17), "Update");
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
            Interlocked.Increment(ref _metadataVersion);
            _lastMetadata = null;
            if (_disposed || _smtc == IntPtr.Zero)
            {
                return;
            }

            IntPtr updater = IntPtr.Zero;
            try
            {
                ThrowIfFailed(InvokeGetPtr(_smtc, 8, out updater), "get_DisplayUpdater");
                if (updater == IntPtr.Zero)
                {
                    return;
                }

                ThrowIfFailed(InvokeCallVoid(updater, 16), "ClearAll");
                ThrowIfFailed(InvokeCallVoid(updater, 17), "Update");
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
                    _ = InvokeRemoveButtonPressed(smtc, token);
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }

            try
            {
                _ = InvokePutBool(smtc, 11, false);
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

    internal static IntPtr TryCreateThumbnailStreamReference(string? thumbnailFilePath)
    {
        if (string.IsNullOrWhiteSpace(thumbnailFilePath) || !File.Exists(thumbnailFilePath))
        {
            return IntPtr.Zero;
        }

        try
        {
            var bytes = TryReadThumbnailBytes(thumbnailFilePath);
            return bytes is { Length: > 0 }
                ? TryCreateThumbnailStreamReferenceFromBytes(bytes)
                : IntPtr.Zero;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private static unsafe IntPtr TryCreateThumbnailStreamReferenceFromBytes(byte[] bytes)
    {
        IntPtr memStream = IntPtr.Zero;
        IntPtr randomAccessStream = IntPtr.Zero;
        IntPtr streamStatics = IntPtr.Zero;
        try
        {
            fixed (byte* pBytes = bytes)
            {
                memStream = SHCreateMemStream(pBytes, (uint)bytes.Length);
            }

            if (memStream == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            var rasIid = IidRandomAccessStream;
            ThrowIfFailed(
                CreateRandomAccessStreamOverStream(memStream, BsosDefault, ref rasIid, out randomAccessStream),
                "CreateRandomAccessStreamOverStream");
            if (randomAccessStream == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            streamStatics = GetActivationFactory(RuntimeClassStreamRef, IidStreamRefStatics);
            // IRandomAccessStreamReferenceStatics: IInspectable(0..5), CreateFromFile(6), CreateFromUri(7), CreateFromStream(8).
            ThrowIfFailed(
                InvokeCreateFromStream(streamStatics, randomAccessStream, out var streamRef),
                "CreateFromStream");
            return streamRef;
        }
        catch
        {
            return IntPtr.Zero;
        }
        finally
        {
            ReleaseCom(ref streamStatics);
            ReleaseCom(ref randomAccessStream);
            ReleaseCom(ref memStream);
        }
    }

    private static byte[]? TryReadThumbnailBytes(string path)
    {
        using var fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fileStream.Length <= 0 || fileStream.Length > MaxThumbnailBytes)
        {
            return null;
        }

        var length = (int)fileStream.Length;
        var bytes = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var read = fileStream.Read(bytes, offset, length - offset);
            if (read <= 0)
            {
                break;
            }

            offset += read;
        }

        if (offset == 0)
        {
            return null;
        }

        if (offset < length)
        {
            Array.Resize(ref bytes, offset);
        }

        return bytes;
    }

    private static void SetHStringProperty(IntPtr target, int slot, string? value, string operation)
    {
        var hstring = CreateHString(value);
        try
        {
            ThrowIfFailed(InvokePutPtr(target, slot, hstring), operation);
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

    private static unsafe int InvokeGetForWindow(IntPtr thisPtr, IntPtr appWindow, ref Guid riid, out IntPtr controls)
    {
        var vtable = *(nint**)thisPtr;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)vtable[6];
        IntPtr result = IntPtr.Zero;
        fixed (Guid* pIid = &riid)
        {
            var hr = fn(thisPtr, appWindow, pIid, &result);
            controls = result;
            return hr;
        }
    }

    private static unsafe int InvokePutBool(IntPtr thisPtr, int slot, bool value)
    {
        var vtable = *(nint**)thisPtr;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, byte, int>)vtable[slot];
        return fn(thisPtr, value ? (byte)1 : (byte)0);
    }

    private static unsafe int InvokePutInt(IntPtr thisPtr, int slot, int value)
    {
        var vtable = *(nint**)thisPtr;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtable[slot];
        return fn(thisPtr, value);
    }

    private static unsafe int InvokePutPtr(IntPtr thisPtr, int slot, IntPtr value)
    {
        var vtable = *(nint**)thisPtr;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vtable[slot];
        return fn(thisPtr, value);
    }

    private static unsafe int InvokeGetPtr(IntPtr thisPtr, int slot, out IntPtr value)
    {
        var vtable = *(nint**)thisPtr;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtable[slot];
        IntPtr result = IntPtr.Zero;
        var hr = fn(thisPtr, &result);
        value = result;
        return hr;
    }

    private static unsafe int InvokeCallVoid(IntPtr thisPtr, int slot)
    {
        var vtable = *(nint**)thisPtr;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtable[slot];
        return fn(thisPtr);
    }

    private static unsafe int InvokeAddButtonPressed(IntPtr thisPtr, IntPtr handler, out long token)
    {
        var vtable = *(nint**)thisPtr;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, long*, int>)vtable[32];
        long result = 0;
        var hr = fn(thisPtr, handler, &result);
        token = result;
        return hr;
    }

    private static unsafe int InvokeRemoveButtonPressed(IntPtr thisPtr, long token)
    {
        var vtable = *(nint**)thisPtr;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, long, int>)vtable[33];
        return fn(thisPtr, token);
    }

    private static unsafe int InvokeCreateFromStream(IntPtr thisPtr, IntPtr streamPtr, out IntPtr instance)
    {
        var vtable = *(nint**)thisPtr;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)vtable[8];
        IntPtr result = IntPtr.Zero;
        var hr = fn(thisPtr, streamPtr, &result);
        instance = result;
        return hr;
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

    [DllImport("shlwapi.dll", ExactSpelling = true)]
    private static unsafe extern IntPtr SHCreateMemStream(byte* pInit, uint cbInit);

    [DllImport("shcore.dll", ExactSpelling = true)]
    private static extern int CreateRandomAccessStreamOverStream(
        IntPtr stream,
        int options,
        ref Guid riid,
        out IntPtr ppv);

    /// <summary>
    /// 纯托管构造的 <c>ITypedEventHandler&lt;SystemMediaTransportControls, SystemMediaTransportControlsButtonPressedEventArgs&gt;</c>
    /// 非托管 vtable 包装，支持 <c>IUnknown</c> / <c>IAgileObject</c>，生命周期跟随 COM 引用计数释放。
    /// vtable 全部使用静态 <c>[UnmanagedCallersOnly]</c> 入口点，避免 <c>Release</c> 释放自身
    /// <see cref="GCHandle"/> 时卸载仍在执行的实例委托 thunk。
    /// </summary>
    internal sealed class ButtonPressedHandler : IDisposable
    {
        private const int ENoInterface = unchecked((int)0x80004002);
        private const int EPointer = unchecked((int)0x80004003);

        private static readonly IntPtr SharedVtablePtr = CreateSharedVtable();

        private Action<int>? _callback;
        private GCHandle _selfHandle;
        private IntPtr _comObjectPtr;
        private int _refCount = 1;
        private int _ownerReleased;
        private int _freed;

        public ButtonPressedHandler(Action<int> callback)
        {
            _callback = callback;
            _selfHandle = GCHandle.Alloc(this);

            // 非托管对象布局：[vtablePtr, gcHandlePtr]，由静态 [UnmanagedCallersOnly] 入口还原托管实例。
            _comObjectPtr = Marshal.AllocHGlobal(IntPtr.Size * 2);
            Marshal.WriteIntPtr(_comObjectPtr, 0, SharedVtablePtr);
            Marshal.WriteIntPtr(_comObjectPtr, IntPtr.Size, GCHandle.ToIntPtr(_selfHandle));
        }

        public IntPtr ComObjectPtr => Volatile.Read(ref _comObjectPtr);

        public bool IsFreed => Volatile.Read(ref _freed) != 0;

        public void Dispose()
        {
            Volatile.Write(ref _callback, null);
            if (Interlocked.Exchange(ref _ownerReleased, 1) == 0)
            {
                _ = ReleaseCore();
            }
        }

        private static unsafe IntPtr CreateSharedVtable()
        {
            var vtable = (nint*)Marshal.AllocHGlobal(IntPtr.Size * 4);
            vtable[0] = (nint)(delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)&QueryInterfaceNative;
            vtable[1] = (nint)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&AddRefNative;
            vtable[2] = (nint)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&ReleaseNative;
            vtable[3] = (nint)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)&InvokeNative;
            return (IntPtr)vtable;
        }

        private static unsafe ButtonPressedHandler? TryFromComPtr(IntPtr thisPtr)
        {
            if (thisPtr == IntPtr.Zero)
            {
                return null;
            }

            var handlePtr = ((nint*)thisPtr)[1];
            if (handlePtr == 0)
            {
                return null;
            }

            var handle = GCHandle.FromIntPtr(handlePtr);
            return handle.IsAllocated ? handle.Target as ButtonPressedHandler : null;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static unsafe int QueryInterfaceNative(IntPtr thisPtr, Guid* riid, IntPtr* ppvObject)
        {
            if (ppvObject is null)
            {
                return EPointer;
            }

            *ppvObject = IntPtr.Zero;
            if (riid is null)
            {
                return ENoInterface;
            }

            try
            {
                var self = TryFromComPtr(thisPtr);
                if (self is null)
                {
                    return ENoInterface;
                }

                var requested = *riid;
                if (requested == IidIUnknown || requested == IidButtonPressedHandler || requested == IidIAgileObject)
                {
                    Interlocked.Increment(ref self._refCount);
                    *ppvObject = thisPtr;
                    return 0;
                }

                return ENoInterface;
            }
            catch
            {
                return ENoInterface;
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint AddRefNative(IntPtr thisPtr)
        {
            try
            {
                var self = TryFromComPtr(thisPtr);
                return self is null ? 0u : (uint)Interlocked.Increment(ref self._refCount);
            }
            catch
            {
                return 0u;
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint ReleaseNative(IntPtr thisPtr)
        {
            try
            {
                var self = TryFromComPtr(thisPtr);
                return self is null ? 0u : self.ReleaseCore();
            }
            catch
            {
                return 0u;
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static unsafe int InvokeNative(IntPtr thisPtr, IntPtr sender, IntPtr args)
        {
            try
            {
                var self = TryFromComPtr(thisPtr);
                var callback = self is null ? null : Volatile.Read(ref self._callback);
                if (callback is not null && args != IntPtr.Zero)
                {
                    var vtable = *(nint**)args;
                    var getButton = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtable[6];
                    int button = 0;
                    if (getButton(args, &button) >= 0)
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

        private uint ReleaseCore()
        {
            var remaining = Interlocked.Decrement(ref _refCount);
            if (remaining <= 0)
            {
                FreeNative();
                return 0;
            }

            return (uint)remaining;
        }

        private void FreeNative()
        {
            if (Interlocked.Exchange(ref _freed, 1) != 0)
            {
                return;
            }

            var comObject = Interlocked.Exchange(ref _comObjectPtr, IntPtr.Zero);
            if (comObject != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(comObject);
            }

            if (_selfHandle.IsAllocated)
            {
                _selfHandle.Free();
            }
        }
    }
}
