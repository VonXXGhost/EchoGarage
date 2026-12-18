using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace EchoGarage.Infrastructure.Audio;

/// <summary>
/// Audio-Only LGPL v2.1 FFmpeg 桥接库（<c>echogarage_ffmpeg.dll</c>）的 P/Invoke 声明与按需加载器。
/// 仅在首次解码非 WAV/AIFF（或扩展格式）音频时触发 DLL 加载，不在程序启动路径上增加任何 IO 开销。
/// 优先从 <c>&lt;AppBase&gt;\tools\ffmpeg\</c> 按拓扑顺序预加载 avutil → swresample → avcodec → avformat → bridge。
/// </summary>
internal static unsafe class FfmpegNative
{
    public const string LibraryName = "echogarage_ffmpeg";

    public const int SeekSet = 0;
    public const int SeekCur = 1;
    public const int SeekEnd = 2;
    public const int SeekSize = 0x10000;

    private static readonly object LoadGate = new();
    private static bool _resolverRegistered;
    private static IntPtr _bridgeHandle;
    private static string? _loadedDirectory;
    private static string? _cachedVersion;

    [StructLayout(LayoutKind.Sequential)]
    internal struct EgAudioInfo
    {
        public int SampleRate;
        public int Channels;
        public int BitsPerSample;
        public int IsLossless;
        public ulong ChannelMask;
        public long DurationUs;
        public long TotalFrames;
        public fixed byte CodecName[64];
        public fixed byte CodecLongName[128];

        public string GetCodecName()
        {
            fixed (byte* ptr = CodecName)
            {
                return ReadUtf8Z(ptr, 64);
            }
        }

        public string GetCodecLongName()
        {
            fixed (byte* ptr = CodecLongName)
            {
                return ReadUtf8Z(ptr, 128);
            }
        }
    }

    public static void EnsureLoaded()
    {
        if (Volatile.Read(ref _bridgeHandle) != IntPtr.Zero)
        {
            return;
        }

        lock (LoadGate)
        {
            if (!_resolverRegistered)
            {
                NativeLibrary.SetDllImportResolver(typeof(FfmpegNative).Assembly, ResolveLibrary);
                _resolverRegistered = true;
            }

            if (Volatile.Read(ref _bridgeHandle) != IntPtr.Zero)
            {
                return;
            }

            Volatile.Write(ref _bridgeHandle, LoadBridgeAndDependencies());
        }
    }

    public static string? LoadedDirectory => Volatile.Read(ref _loadedDirectory);

    public static string GetVersionInfo()
    {
        var cached = Volatile.Read(ref _cachedVersion);
        if (cached is not null)
        {
            return cached;
        }

        EnsureLoaded();
        var buf = stackalloc byte[256];
        eg_ffmpeg_version(buf, 256);
        var version = ReadUtf8Z(buf, 256);
        Volatile.Write(ref _cachedVersion, version);
        return version;
    }

    private static IntPtr ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibraryName, StringComparison.OrdinalIgnoreCase))
        {
            return IntPtr.Zero;
        }

        var existing = Volatile.Read(ref _bridgeHandle);
        if (existing != IntPtr.Zero)
        {
            return existing;
        }

        lock (LoadGate)
        {
            var handle = Volatile.Read(ref _bridgeHandle);
            if (handle == IntPtr.Zero)
            {
                handle = LoadBridgeAndDependencies();
                Volatile.Write(ref _bridgeHandle, handle);
            }

            return handle;
        }
    }

    private static IntPtr LoadBridgeAndDependencies()
    {
        var directory = LocateFfmpegDirectory();
        if (directory is null)
        {
            throw new DllNotFoundException(
                "未找到 FFmpeg 音频解码组件（tools\\ffmpeg\\echogarage_ffmpeg.dll）。" +
                "请确认发布包或构建目录中的 tools\\ffmpeg 文件夹完整。");
        }

        // 按 FFmpeg LGPL 共享库依赖拓扑顺序显式预加载，避免依赖进程 PATH 或工作目录。
        string[] dependencyPrefixes = ["avutil-*.dll", "swresample-*.dll", "avcodec-*.dll", "avformat-*.dll"];
        foreach (var pattern in dependencyPrefixes)
        {
            var matches = Directory.GetFiles(directory, pattern, SearchOption.TopDirectoryOnly);
            if (matches.Length == 0)
            {
                throw new DllNotFoundException(
                    $"未找到 FFmpeg 运行库（{pattern}），搜索目录：{directory}。");
            }

            Array.Sort(matches, StringComparer.OrdinalIgnoreCase);
            NativeLibrary.Load(matches[^1]);
        }

        var bridgePath = Path.Combine(directory, "echogarage_ffmpeg.dll");
        var handle = NativeLibrary.Load(bridgePath);
        Volatile.Write(ref _loadedDirectory, directory);
        return handle;
    }

    internal static string? LocateFfmpegDirectory()
    {
        var baseDir = AppContext.BaseDirectory;
        var direct = Path.Combine(baseDir, "tools", "ffmpeg");
        if (File.Exists(Path.Combine(direct, "echogarage_ffmpeg.dll")))
        {
            return direct;
        }

        if (File.Exists(Path.Combine(baseDir, "echogarage_ffmpeg.dll")))
        {
            return baseDir;
        }

        // 开发与测试场景：向上探测仓库根下的 tools\ffmpeg。
        var probe = new DirectoryInfo(baseDir);
        for (var depth = 0; depth < 7 && probe is not null; depth++)
        {
            var candidate = Path.Combine(probe.FullName, "tools", "ffmpeg");
            if (File.Exists(Path.Combine(candidate, "echogarage_ffmpeg.dll")))
            {
                return candidate;
            }

            probe = probe.Parent;
        }

        return null;
    }

    internal static string ReadUtf8Z(byte* ptr, int maxBytes)
    {
        if (ptr is null || maxBytes <= 0)
        {
            return string.Empty;
        }

        var len = 0;
        while (len < maxBytes && ptr[len] != 0)
        {
            len++;
        }

        return len == 0 ? string.Empty : Encoding.UTF8.GetString(ptr, len);
    }

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void eg_ffmpeg_version(byte* buf, int bufLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int eg_decoder_open(
        delegate* unmanaged[Cdecl]<IntPtr, byte*, int, int> readCb,
        delegate* unmanaged[Cdecl]<IntPtr, long, int, long> seekCb,
        IntPtr opaque,
        byte* filenameHintUtf8,
        EgAudioInfo* outInfo,
        IntPtr* outHandle,
        byte* errBuf,
        int errBufLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int eg_decoder_read_float(
        IntPtr handle,
        float* outSamples,
        int maxFloats,
        byte* errBuf,
        int errBufLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int eg_decoder_seek_frame(
        IntPtr handle,
        long targetFrame,
        byte* errBuf,
        int errBufLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern long eg_decoder_tell_frame(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void eg_decoder_close(IntPtr handle);
}
