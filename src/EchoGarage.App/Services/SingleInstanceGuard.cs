using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace EchoGarage.App.Services;

/// <summary>
/// Ensures a single running instance and forwards file-open requests from Explorer.
/// Falls back gracefully when the process cannot take the mutex (for example when the
/// whole app is started twice at the same moment) and when pipes are unavailable.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = @"Local\EchoGarage.SingleInstance";
    private const string PipeNamePrefix = "EchoGarage.Ipc.";
    private const string ActivateToken = "\u0001ACTIVATE";
    private const int ConnectTimeoutMs = 1500;
    private const int RetryDelayMs = 50;
    private const int MaxPayloadBytes = 1024 * 1024;
    private static readonly TimeSpan ClientReadTimeout = TimeSpan.FromSeconds(3);
    private static readonly string DefaultPipeName = BuildDefaultPipeName();

    private readonly string _mutexName;
    private readonly string _pipeName;
    private Mutex? _mutex;
    private CancellationTokenSource? _serverCts;

    public SingleInstanceGuard()
        : this(MutexName, DefaultPipeName)
    {
    }

    internal SingleInstanceGuard(string mutexName, string pipeName)
    {
        _mutexName = mutexName;
        _pipeName = pipeName;
    }

    public bool TryAcquire()
    {
        try
        {
            _mutex = new Mutex(initiallyOwned: true, _mutexName, out var createdNew);
            if (createdNew)
            {
                return true;
            }

            _mutex.Dispose();
            _mutex = null;
            return false;
        }
        catch
        {
            // If the mutex cannot be created we prefer starting rather than refusing to run.
            return true;
        }
    }

    public bool ForwardToPrimary(IReadOnlyList<string> args)
    {
        var files = FileArgumentParser.ExtractAudioFiles(args);
        var deadline = Environment.TickCount64 + ConnectTimeoutMs;

        while (true)
        {
            var remainingMs = (int)(deadline - Environment.TickCount64);
            if (remainingMs <= 0)
            {
                return false;
            }

            try
            {
                using var client = new NamedPipeClientStream(
                    ".",
                    _pipeName,
                    PipeDirection.Out,
                    PipeOptions.CurrentUserOnly);
                client.Connect(remainingMs);
                using var writer = new StreamWriter(client, Encoding.UTF8);
                writer.WriteLine(ActivateToken);
                foreach (var file in files)
                {
                    writer.WriteLine(file);
                }

                writer.Flush();
                return true;
            }
            catch (FileNotFoundException)
            {
                var waitMs = Math.Min(RetryDelayMs, (int)(deadline - Environment.TickCount64));
                if (waitMs <= 0)
                {
                    return false;
                }

                Thread.Sleep(waitMs);
            }
            catch
            {
                return false;
            }
        }
    }

    public void StartServer(Action<IReadOnlyList<string>> onFilesReceived)
    {
        _serverCts = new CancellationTokenSource();
        _ = Task.Run(() => ServerLoopAsync(onFilesReceived, _serverCts.Token));
    }

    private async Task ServerLoopAsync(Action<IReadOnlyList<string>> onFilesReceived, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                // Hand off draining the connected instance and immediately loop to open the
                // next listening instance so simultaneous Explorer launches never hit a pipe gap.
                var connected = server;
                server = null;
                _ = Task.Run(() => HandleClientAsync(connected, onFilesReceived, cancellationToken), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                try
                {
                    await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
            finally
            {
                if (server is not null)
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task HandleClientAsync(
        NamedPipeServerStream server,
        Action<IReadOnlyList<string>> onFilesReceived,
        CancellationToken shutdownToken)
    {
        await using (server)
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
            readCts.CancelAfter(ClientReadTimeout);

            using var memory = new MemoryStream();
            var buffer = new byte[4096];
            try
            {
                while (true)
                {
                    var remaining = MaxPayloadBytes - (int)memory.Length;
                    if (remaining <= 0)
                    {
                        // Reject payloads that exceed the 1 MB cap instead of accepting truncated/malformed input.
                        var extra = await server.ReadAsync(buffer.AsMemory(0, 1), readCts.Token).ConfigureAwait(false);
                        if (extra > 0)
                        {
                            return;
                        }

                        break;
                    }

                    var toRead = Math.Min(buffer.Length, remaining);
                    var read = await server.ReadAsync(buffer.AsMemory(0, toRead), readCts.Token).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    memory.Write(buffer, 0, read);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (IOException)
            {
                return;
            }

            var payload = Encoding.UTF8.GetString(memory.GetBuffer().AsSpan(0, (int)memory.Length));
            var lines = new List<string>();
            using (var reader = new StringReader(payload))
            {
                string? line;
                while ((line = reader.ReadLine()) is not null)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        lines.Add(line);
                    }
                }
            }

            var activated = lines.Any(item => string.Equals(item, ActivateToken, StringComparison.Ordinal));
            var files = lines
                .Where(item => !string.Equals(item, ActivateToken, StringComparison.Ordinal))
                .ToList();

            if (lines.Count > 0 || activated)
            {
                onFilesReceived(files);
            }
        }
    }

    public void Dispose()
    {
        try
        {
            _serverCts?.Cancel();
            _serverCts?.Dispose();
            _serverCts = null;
        }
        catch
        {
            // Ignore.
        }

        if (_mutex is not null)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch
            {
                // Not owned anymore.
            }

            _mutex.Dispose();
            _mutex = null;
        }
    }

    private static string BuildDefaultPipeName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var userSid = identity.User?.Value ?? "default";
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(userSid));
        return PipeNamePrefix + Convert.ToHexString(hash)[..12];
    }
}

public static class FileArgumentParser
{
    public static IReadOnlyList<string> ExtractAudioFiles(IReadOnlyList<string> args)
    {
        var result = new List<string>();
        if (args.Count == 0)
        {
            return result;
        }

        var skipNext = false;
        var skipPositionalUntilSwitch = false;
        foreach (var arg in args)
        {
            if (string.IsNullOrWhiteSpace(arg))
            {
                continue;
            }

            if (skipNext)
            {
                skipNext = false;
                continue;
            }

            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                // --visualizer / --waveform / --chords 后面跟 2–3 个位置参数（音频、截图、可选秒数），它们都不是“启动时打开的文件”。
                skipPositionalUntilSwitch = string.Equals(arg, "--visualizer", StringComparison.OrdinalIgnoreCase) ||
                                            string.Equals(arg, "--waveform", StringComparison.OrdinalIgnoreCase) ||
                                            string.Equals(arg, "--chords", StringComparison.OrdinalIgnoreCase);
                skipNext = string.Equals(arg, "--screenshot", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(arg, "--screenshot-all", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(arg, "--play-file", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(arg, "--seek-seconds", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(arg, "--search", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (skipPositionalUntilSwitch)
            {
                continue;
            }

            if (arg.StartsWith("/", StringComparison.Ordinal) && arg.Length <= 3)
            {
                continue;
            }

            var path = arg.Trim('"');
            try
            {
                path = Path.GetFullPath(path);
            }
            catch
            {
                continue;
            }

            if (Directory.Exists(path))
            {
                try
                {
                    var options = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true
                    };
                    result.AddRange(Directory.EnumerateFiles(path, "*", options)
                        .Where(CoreServices.IsSupportedAudio));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Ignore inaccessible folders instead of aborting startup/forwarding.
                }
            }
            else if (File.Exists(path) && CoreServices.IsSupportedAudio(path))
            {
                result.Add(path);
            }
        }

        return result;
    }

    private static class CoreServices
    {
        public static bool IsSupportedAudio(string path) => EchoGarage.Core.Services.PathUtil.IsSupportedAudio(path);
    }
}
