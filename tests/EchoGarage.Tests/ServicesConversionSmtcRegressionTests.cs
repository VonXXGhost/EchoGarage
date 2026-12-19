using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Windows.Input;
using EchoGarage.App.Services;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Configuration;
using EchoGarage.Infrastructure.Conversion;
using EchoGarage.Infrastructure.Logging;
using EchoGarage.Infrastructure.Tagging;
using EchoGarage.Infrastructure.WebTags;
using EchoGarage.Infrastructure.Windows;
using EchoGarage.Tests.Fixtures.WebTags;
using NAudio.Wave;

namespace EchoGarage.Tests;

public sealed class ServicesConversionSmtcRegressionTests
{
    private static readonly byte[] OneByOnePngBytes =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x60, 0x60, 0x60, 0x60,
        0x00, 0x00, 0x00, 0x05, 0x00, 0x01, 0x87, 0xB8,
        0x14, 0xAB, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45,
        0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82
    ];

    // ------------------------------------------------------------------
    // 1. ShellRecycleBin (ADR-021)
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(@"\\demo-server\share\Demo Track 01.wav")]
    [InlineData(@"//demo-server/share/Demo Track 01.wav")]
    [InlineData(@"\\?\UNC\demo-server\share\Demo Track 01.wav")]
    public void ShellRecycleBin_RejectsUncPaths_WithWarning(string uncPath)
    {
        var logger = new RecordingLogger();
        var recycleBin = new ShellRecycleBin(logger);

        var deleted = recycleBin.TryDelete(uncPath);

        Assert.False(deleted);
        Assert.Contains(logger.Warnings, msg => msg.Contains("UNC", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(DriveType.Network)]
    [InlineData(DriveType.Removable)]
    [InlineData(DriveType.CDRom)]
    public void ShellRecycleBin_RejectsNonRecyclableDriveTypes_WithoutDeletingFile(DriveType driveType)
    {
        using var workspace = new TempWorkspace();
        var file = workspace.Combine("Demo Track 01.wav");
        File.WriteAllText(file, "keep-me");
        var logger = new RecordingLogger();
        var recycleBin = new ShellRecycleBin(logger, _ => driveType);

        var deleted = recycleBin.TryDelete(file);

        Assert.False(deleted);
        Assert.True(File.Exists(file));
        Assert.Contains(logger.Warnings, msg => msg.Contains(driveType.ToString(), StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------
    // 2. JsonSettingsService
    // ------------------------------------------------------------------

    [Fact]
    public async Task JsonSettingsService_SaveBeforeLoad_DoesNotOverwriteExistingSettings()
    {
        using var workspace = new TempWorkspace();
        var paths = new AppPaths(workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new RecordingLogger();

        var initial = new JsonSettingsService(paths, logger);
        await initial.LoadAsync();
        initial.Current.Volume = 0.42;
        initial.Current.Theme = ThemeKind.WarmPaper;
        await initial.SaveAsync();

        var originalContent = await File.ReadAllTextAsync(paths.SettingsFile);

        // Fresh instance before LoadAsync completes: SaveImmediately / SaveAsync must be no-ops.
        var unloaded = new JsonSettingsService(paths, logger);
        unloaded.Current.Volume = 0.99;
        unloaded.Current.Theme = ThemeKind.MidnightVinyl;
        unloaded.SaveImmediately();
        await unloaded.SaveAsync();

        Assert.Equal(originalContent, await File.ReadAllTextAsync(paths.SettingsFile));
    }

    [Fact]
    public async Task JsonSettingsService_NullJsonLiteral_BacksUpAndResetsToDefaults()
    {
        using var workspace = new TempWorkspace();
        var paths = new AppPaths(workspace.Combine("state"));
        paths.EnsureCreated();
        await File.WriteAllTextAsync(paths.SettingsFile, "null");

        var logger = new RecordingLogger();
        var service = new JsonSettingsService(paths, logger);
        await service.LoadAsync();

        Assert.Equal(0.75, service.Current.Volume, 3);
        Assert.NotEmpty(Directory.GetFiles(paths.ConfigDirectory, "settings.json.corrupt-*"));
        Assert.NotEmpty(logger.Errors);
    }

    [Fact]
    public async Task JsonSettingsService_NullColumnPresetEntries_NormalizedWithoutCrash()
    {
        using var workspace = new TempWorkspace();
        var paths = new AppPaths(workspace.Combine("state"));
        paths.EnsureCreated();
        await File.WriteAllTextAsync(
            paths.SettingsFile,
            """
            {
              "schemaVersion": 1,
              "volume": 0.37,
              "columnPresets": [
                null,
                { "name": null, "columns": null },
                { "name": "  Demo Preset  ", "columns": null }
              ]
            }
            """);

        var logger = new RecordingLogger();
        var service = new JsonSettingsService(paths, logger);
        await service.LoadAsync();

        Assert.Equal(0.37, service.Current.Volume, 3);
        Assert.Contains(service.Current.ColumnPresets, p => p.Name == "Demo Preset");
        Assert.DoesNotContain(service.Current.ColumnPresets, p => p is null || string.IsNullOrWhiteSpace(p.Name));
        Assert.Empty(Directory.GetFiles(paths.ConfigDirectory, "settings.json.corrupt-*"));
    }

    [Fact]
    public async Task JsonSettingsService_TransientUnreadableFile_DoesNotOverwriteOrBackup()
    {
        using var workspace = new TempWorkspace();
        var paths = new AppPaths(workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new RecordingLogger();

        var writer = new JsonSettingsService(paths, logger);
        await writer.LoadAsync();
        writer.Current.Volume = 0.33;
        await writer.SaveAsync();
        var originalContent = await File.ReadAllTextAsync(paths.SettingsFile);

        using (var exclusiveLock = new FileStream(paths.SettingsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var reader = new JsonSettingsService(paths, logger);
            await reader.LoadAsync();

            // Subsequent saves on exit must NOT clobber the locked user settings once unlocked.
            reader.Current.Volume = 0.91;
            reader.SaveImmediately();
            await reader.SaveAsync();
        }

        Assert.Equal(originalContent, await File.ReadAllTextAsync(paths.SettingsFile));
        Assert.Empty(Directory.GetFiles(paths.ConfigDirectory, "settings.json.corrupt-*"));
        Assert.NotEmpty(logger.Errors);
    }

    // ------------------------------------------------------------------
    // 3. WindowsSmtcService (Thumbnail Stream + UnmanagedCallersOnly COM Handler)
    // ------------------------------------------------------------------

    [Fact]
    public async Task WindowsSmtc_TryCreateThumbnailStreamReference_HandlesValidAndInvalidFiles()
    {
        Assert.Equal(IntPtr.Zero, WindowsSmtcService.TryCreateThumbnailStreamReference(null));
        Assert.Equal(IntPtr.Zero, WindowsSmtcService.TryCreateThumbnailStreamReference(string.Empty));

        using var workspace = new TempWorkspace();
        var emptyFile = workspace.Combine("empty.png");
        await File.WriteAllBytesAsync(emptyFile, []);
        Assert.Equal(IntPtr.Zero, WindowsSmtcService.TryCreateThumbnailStreamReference(emptyFile));

        var coverFile = workspace.Combine("cover.png");
        await File.WriteAllBytesAsync(coverFile, OneByOnePngBytes);
        var streamRef = WindowsSmtcService.TryCreateThumbnailStreamReference(coverFile);
        if (streamRef != IntPtr.Zero)
        {
            Marshal.Release(streamRef);
        }
    }

    [Fact]
    public void WindowsSmtc_ButtonPressedHandler_ComRefCountAndReleaseAfterDispose_SurvivesGc()
    {
        var handler = new WindowsSmtcService.ButtonPressedHandler(_ => { });
        var comPtr = handler.ComObjectPtr;
        Assert.NotEqual(IntPtr.Zero, comPtr);

        var vtable = Marshal.ReadIntPtr(comPtr);
        var qi = Marshal.GetDelegateForFunctionPointer<ComQueryInterfaceDelegate>(Marshal.ReadIntPtr(vtable, 0 * IntPtr.Size));
        var addRef = Marshal.GetDelegateForFunctionPointer<ComAddRefDelegate>(Marshal.ReadIntPtr(vtable, 1 * IntPtr.Size));
        var release = Marshal.GetDelegateForFunctionPointer<ComReleaseDelegate>(Marshal.ReadIntPtr(vtable, 2 * IntPtr.Size));

        var iidUnknown = new Guid("00000000-0000-0000-c000-000000000046");
        var iidAgile = new Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90");
        var iidBogus = Guid.NewGuid();

        Assert.Equal(0, qi(comPtr, ref iidUnknown, out var unknownPtr));
        Assert.Equal(comPtr, unknownPtr);
        Assert.Equal(0, qi(comPtr, ref iidAgile, out var agilePtr));
        Assert.Equal(comPtr, agilePtr);
        Assert.Equal(unchecked((int)0x80004002), qi(comPtr, ref iidBogus, out var bogusPtr));
        Assert.Equal(IntPtr.Zero, bogusPtr);

        // Refcount is now 3 (owner + 2 QI). Add one more via AddRef -> 4.
        Assert.Equal(4u, addRef(comPtr));

        // Drop owner ref via Dispose -> 3 remaining, native memory still alive.
        handler.Dispose();
        handler.Dispose(); // Idempotent.
        Assert.False(handler.IsFreed);

        Assert.Equal(2u, release(comPtr));
        Assert.Equal(1u, release(comPtr));

        // Drop the last COM ref from native side after owner Dispose and force GC.
        Assert.Equal(0u, release(comPtr));
        Assert.True(handler.IsFreed);

        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ComQueryInterfaceDelegate(IntPtr thisPtr, ref Guid riid, out IntPtr ppvObject);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ComAddRefDelegate(IntPtr thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ComReleaseDelegate(IntPtr thisPtr);

    // ------------------------------------------------------------------
    // 4. PcmWavWriter & AudioConverter (Multichannel WAVE_FORMAT_EXTENSIBLE)
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(3, 0u, 0x0007u)]
    [InlineData(4, 0u, 0x0033u)]
    [InlineData(5, 0u, 0x0037u)]
    [InlineData(6, 0u, 0x003Fu)]
    [InlineData(7, 0u, 0x013Fu)]
    [InlineData(8, 0u, 0x063Fu)]
    [InlineData(6, 0x060Fu, 0x060Fu)]
    public void PcmWavWriter_ResolveChannelMask_UsesExplicitOrStandardWindowsDefault(
        int channels, uint inputMask, uint expectedMask)
    {
        Assert.Equal(expectedMask, PcmWavWriter.ResolveChannelMask(channels, inputMask));
    }

    [Fact]
    public void PcmWavWriter_SixChannelAudio_EmitsExtensibleHeaderAndFrameAlignedFrames()
    {
        using var workspace = new TempWorkspace();
        const int frames = 5000;

        var wav16 = workspace.Combine("surround16.wav");
        var written16 = PcmWavWriter.Write(
            new SilentMultichannelSampleProvider(48000, 6, frames),
            wav16,
            bitDepth: 16,
            enableDither: false,
            channelMask: 0);
        Assert.Equal(frames, written16);
        AssertExtensibleMultichannelWav(wav16, expectedChannels: 6, expectedBits: 16, expectedMask: 0x3F, expectedFrames: frames);

        var wav16Dither = workspace.Combine("surround16-dither.wav");
        var written16Dither = PcmWavWriter.Write(
            new SilentMultichannelSampleProvider(48000, 6, frames),
            wav16Dither,
            bitDepth: 16,
            enableDither: true,
            channelMask: 0x3F);
        Assert.Equal(frames, written16Dither);
        AssertExtensibleMultichannelWav(wav16Dither, expectedChannels: 6, expectedBits: 16, expectedMask: 0x3F, expectedFrames: frames);

        var wav24 = workspace.Combine("surround24.wav");
        var written24 = PcmWavWriter.Write(
            new SilentMultichannelSampleProvider(48000, 6, frames),
            wav24,
            bitDepth: 24,
            channelMask: 0x3F);
        Assert.Equal(frames, written24);
        AssertExtensibleMultichannelWav(wav24, expectedChannels: 6, expectedBits: 24, expectedMask: 0x3F, expectedFrames: frames);
    }

    [Fact]
    public async Task AudioConverter_SixChannelWavToFlac_EncodesCleanlyWithFlacExe()
    {
        var flacPath = TestTools.ResolveTool("flac.exe");
        if (flacPath is null)
        {
            Assert.Skip("tools\\flac.exe is not available.");
        }

        using var workspace = new TempWorkspace();
        var paths = new AppPaths(workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new RecordingLogger();

        var sourceWav = ExtensibleWaveFile.Create(
            workspace.Combine("Demo Track 01 (5.1).wav"),
            channels: 6,
            sampleRate: 48000,
            frames: 4800,
            bitsPerSample: 24,
            extensible: true);

        var outputFlac = workspace.Combine("out", "Demo Track 01 (5.1).flac");
        var converter = new AudioConverter(new TagLibTagService(logger), logger, paths);
        var preset = new ConversionPreset
        {
            Name = "flac-5.1",
            Format = ConversionFormat.Flac,
            Quality = 5,
            BitDepth = ConversionBitDepth.Pcm24,
            CopyTags = false,
            CopyCover = false
        };

        var result = await converter.ConvertAsync(
            new ConversionRequest(sourceWav, outputFlac, preset, new ConversionEncoderPaths { FlacPath = flacPath }),
            progress: null);

        Assert.True(result.Success, result.Error);
        Assert.True(File.Exists(outputFlac));
        Assert.Equal("fLaC", Encoding.ASCII.GetString(File.ReadAllBytes(outputFlac), 0, 4));

        using var encoded = TagLib.File.Create(outputFlac);
        Assert.Equal(6, encoded.Properties.AudioChannels);
        Assert.Equal(48000, encoded.Properties.AudioSampleRate);
    }

    private static void AssertExtensibleMultichannelWav(
        string path, int expectedChannels, int expectedBits, int expectedMask, long expectedFrames)
    {
        using var reader = new WaveFileReader(path);
        Assert.Equal(WaveFormatEncoding.Extensible, reader.WaveFormat.Encoding);
        Assert.Equal(expectedChannels, reader.WaveFormat.Channels);
        Assert.Equal(expectedBits, reader.WaveFormat.BitsPerSample);
        Assert.Equal(expectedMask, MediaDecoder.TryGetChannelMask(reader.WaveFormat));
        Assert.Equal(expectedFrames * reader.WaveFormat.BlockAlign, reader.Length);
    }

    // ------------------------------------------------------------------
    // 5. ExternalEncoderRunner cancellation cleanup
    // ------------------------------------------------------------------

    [Fact]
    public async Task ExternalEncoderRunner_Canceled_KillsTreeAndReleasesFileHandleBeforeReturning()
    {
        using var workspace = new TempWorkspace();
        var tempFolder = workspace.CreateFolder("enc-cancel");
        var lockedFile = Path.Combine(tempFolder, "output.log");
        var runner = new ExternalEncoderRunner();

        using var cts = new CancellationTokenSource();
        var script =
            $"$s = [System.IO.File]::Open('{lockedFile.Replace("'", "''")}', " +
            "[System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None); " +
            "try { Start-Sleep -Seconds 30 } finally { $s.Dispose() }";
        var runTask = runner.RunAsync(
            "powershell.exe",
            ["-NoProfile", "-NonInteractive", "-Command", script],
            cts.Token);

        // 等待子进程确实创建并独占打开目标文件后再触发取消，避免竞态假通过或过早退出。
        var waitDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!File.Exists(lockedFile) && !runTask.IsCompleted && DateTime.UtcNow < waitDeadline)
        {
            await Task.Delay(25);
        }

        Assert.True(File.Exists(lockedFile), "Child process did not create the locked file before cancellation.");
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);

        // Because RunAsync waits for the killed process tree to exit before returning,
        // deleting the directory holding the exclusively opened file must succeed immediately.
        Directory.Delete(tempFolder, recursive: true);
        Assert.False(Directory.Exists(tempFolder));
    }

    // ------------------------------------------------------------------
    // 6. HotkeyService & MediaKeyHookService
    // ------------------------------------------------------------------

    [Fact]
    public void HotkeyService_ToWpfKey_MapsBackspaceToKeyBack()
    {
        Assert.Equal(Key.Back, HotkeyService.ToWpfKey("Backspace"));
        Assert.Equal(Key.Back, HotkeyService.ToWpfKey("backspace"));
        Assert.Equal(Key.OemSemicolon, HotkeyService.ToWpfKey("Semicolon"));
    }

    [Fact]
    public void MediaKeyHookService_OverlappingBeginCapture_BalancesRefCount()
    {
        var initialRefCount = MediaKeyHookService.RefCount;
        Action<string, HotkeyModifiers> first = (_, _) => { };
        Action<string, HotkeyModifiers> second = (_, _) => { };

        try
        {
            MediaKeyHookService.BeginCapture(first);
            Assert.Equal(initialRefCount + 1, MediaKeyHookService.RefCount);

            // Overlapping capture replaces handler without leaking a second hook reference.
            MediaKeyHookService.BeginCapture(second);
            Assert.Equal(initialRefCount + 1, MediaKeyHookService.RefCount);

            // Stale EndCapture(first) is ignored because second owns capture.
            MediaKeyHookService.EndCapture(first);
            Assert.Equal(initialRefCount + 1, MediaKeyHookService.RefCount);

            MediaKeyHookService.EndCapture(second);
            Assert.Equal(initialRefCount, MediaKeyHookService.RefCount);
        }
        finally
        {
            MediaKeyHookService.EndCapture(second);
            MediaKeyHookService.EndCapture(first);
        }
    }

    // ------------------------------------------------------------------
    // 7. CoverImageService concurrency & Dispose safety
    // ------------------------------------------------------------------

    [Fact]
    public async Task CoverImageService_ConcurrentLoadsAndInvalidate_KeepsBudgetConsistent()
    {
        using var workspace = new TempWorkspace();
        var coverFile = workspace.Combine("cover.png");
        await File.WriteAllBytesAsync(coverFile, OneByOnePngBytes);
        var logger = new RecordingLogger();
        var cache = new FastCoverCache(workspace.Root, coverFile);
        using var service = new CoverImageService(cache, logger);

        var keys = Enumerable.Range(0, 12).Select(i => $"album_demo_{i:00}").ToArray();
        var tasks = new List<Task>();
        for (var round = 0; round < 4; round++)
        {
            foreach (var key in keys)
            {
                var req = new CoverRequest(workspace.Combine($"{key}.flac"), key, DateTime.UtcNow, 128);
                tasks.Add(Task.Run(() => service.GetAsync(req, 64)));
                if (round % 2 == 1)
                {
                    tasks.Add(Task.Run(() => service.Invalidate(key)));
                }
            }
        }

        await Task.WhenAll(tasks);

        var (entries, bytes) = service.MemoryCacheStats;
        Assert.Equal(service.CachedImageCount, entries);
        Assert.True(bytes >= 0);

        foreach (var key in keys)
        {
            service.Invalidate(key);
        }

        var (afterEntries, afterBytes) = service.MemoryCacheStats;
        Assert.Equal(0, service.CachedImageCount);
        Assert.Equal(0, afterEntries);
        Assert.Equal(0, afterBytes);
    }

    [Fact]
    public async Task CoverImageService_DisposeWhileLoadsInFlight_DoesNotThrowObjectDisposed()
    {
        using var workspace = new TempWorkspace();
        var coverFile = workspace.Combine("cover.png");
        await File.WriteAllBytesAsync(coverFile, OneByOnePngBytes);
        var logger = new RecordingLogger();
        var cache = new GateCoverCache(workspace.Root, coverFile);
        var service = new CoverImageService(cache, logger);

        // Start 4 distinct loads so 3 hold the concurrency semaphore and 1 waits on WaitAsync.
        var loadTasks = Enumerable.Range(0, 4)
            .Select(i => service.GetAsync(
                new CoverRequest(workspace.Combine($"Demo Track {i:00}.flac"), $"album_demo_{i:00}", DateTime.UtcNow, 128),
                64))
            .ToArray();

        await cache.WaitForArrivalsAsync(3, TimeSpan.FromSeconds(5));

        service.Dispose();
        cache.Release();

        foreach (var task in loadTasks)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
                // Expected when cancelled by Dispose().
            }
        }

        Assert.Equal(0, service.CachedImageCount);
        Assert.Equal((0, 0), service.MemoryCacheStats);
    }

    // ------------------------------------------------------------------
    // 8. FileLogger.Flush
    // ------------------------------------------------------------------

    [Fact]
    public void FileLogger_Flush_PersistsPendingEntriesBeforeDispose()
    {
        using var workspace = new TempWorkspace();
        var paths = new AppPaths(workspace.Combine("logs"));
        paths.EnsureCreated();

        using var logger = new FileLogger(paths);
        logger.Info("flush-marker-alpha");
        logger.Error("flush-marker-beta", new InvalidOperationException("demo-crash"));

        logger.Flush(TimeSpan.FromSeconds(2));

        var logFile = Assert.Single(Directory.GetFiles(paths.LogsDirectory, "echogarage-*.log"));
        using var stream = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var content = reader.ReadToEnd();

        Assert.Contains("flush-marker-alpha", content, StringComparison.Ordinal);
        Assert.Contains("flush-marker-beta", content, StringComparison.Ordinal);
        Assert.Contains("demo-crash", content, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------
    // 9. WebTags (Japanese middle-dot, client reuse, body I/O error, bad proxy)
    // ------------------------------------------------------------------

    [Fact]
    public void AppleMusicHtmlParser_ParseGenreFromQuaternary_SupportsJapaneseMiddleDot()
    {
        const string html = """
            <!doctype html>
            <html><body>
            <script id="serialized-server-data" type="application/json">
            {
              "data": [
                {
                  "data": {
                    "sections": [
                      {
                        "itemKind": "containerDetailHeaderLockup",
                        "items": [
                          {
                            "title": "Demo Album A",
                            "subtitleLinks": [{ "title": "Demo Artist" }],
                            "quaternaryTitle": "デモジャンル・2025年",
                            "trackCount": 1,
                            "contentDescriptor": { "identifiers": { "storeAdamID": "0000000010" } }
                          }
                        ]
                      }
                    ]
                  }
                }
              ]
            }
            </script>
            </body></html>
            """;

        var parser = new AppleMusicHtmlParser(new RecordingLogger());
        var parsed = parser.ParseReleasePage(html);

        Assert.Equal("デモジャンル", parsed.Release.AlbumFields[WebTagFieldKeys.Genre]);
    }

    [Fact]
    public async Task AppleMusicWebTagSource_DerivedSearch_ReusesHttpClientAndSkipsBodyIoFailure()
    {
        var createCount = 0;
        var handler = new FakeHttpMessageHandler(request =>
        {
            var uri = request.RequestUri!.AbsoluteUri;
            if (uri.Contains("/search?", StringComparison.Ordinal))
            {
                return HttpTestResponses.Html(WebTagTestFixtures.SearchPageTracksOnly);
            }

            if (uri.Contains("/album/0000000003", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ThrowingStreamContent("text/html")
                };
            }

            return HttpTestResponses.Html(WebTagTestFixtures.ReleasePageWithComposer);
        });

        var factory = new WebTagHttpClientFactory(() =>
        {
            createCount++;
            return handler;
        });
        var logger = new RecordingLogger();
        var source = new AppleMusicWebTagSource(factory, new FakeSettingsService(), logger);

        var results = await source.SearchAsync(
            new WebTagSearchQuery(WebTagSourceIds.AppleMusicJp, "Demo Album A"),
            CancellationToken.None);

        Assert.Equal(1, createCount);
        Assert.Equal(4, results.Count);
        Assert.DoesNotContain(results, item => item.ReleaseId == "0000000003");
        Assert.Contains(logger.Warnings, msg => msg.Contains("跳过", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppleMusicWebTagSource_InvalidCustomProxy_WrapsAsWebTagSourceException()
    {
        var settings = new FakeSettingsService
        {
            Current = new AppSettings
            {
                Network = new NetworkSettings
                {
                    ProxyMode = WebProxyMode.Custom,
                    CustomProxyUrl = "socks5://127.0.0.1:1080"
                }
            }
        };
        var source = new AppleMusicWebTagSource(new WebTagHttpClientFactory(), settings, new RecordingLogger());

        await Assert.ThrowsAsync<WebTagSourceException>(() =>
            source.SearchAsync(new WebTagSearchQuery(WebTagSourceIds.AppleMusicJp, "Demo Album A"), CancellationToken.None));
    }

    [Fact]
    public async Task WebTagService_DownloadCoverAsync_BodyIoFailure_WrapsAsWebTagSourceException()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ThrowingStreamContent("image/jpeg")
        });
        var service = new WebTagService(
            [],
            new FakeSettingsService(),
            new WebTagHttpClientFactory(() => handler),
            new RecordingLogger());

        await Assert.ThrowsAsync<WebTagSourceException>(() =>
            service.DownloadCoverAsync("https://is1-ssl.mzstatic.com/image/thumb/demo/1200x1200bb.jpg", CancellationToken.None));
    }

    // ------------------------------------------------------------------
    // 10. SingleInstanceGuard & FileArgumentParser
    // ------------------------------------------------------------------

    [Fact]
    public async Task SingleInstanceGuard_ConcurrentForwards_DeliverAllBatchesWithoutGap()
    {
        using var workspace = new TempWorkspace();
        var track1 = TestAudio.CreateWav(workspace.Combine("Demo Track 01.wav"), seconds: 1);
        var track2 = TestAudio.CreateWav(workspace.Combine("Demo Track 02.wav"), seconds: 1);

        var id = Guid.NewGuid().ToString("N");
        var mutexName = $@"Local\EchoGarage.Test.{id}";
        var pipeName = $"EchoGarage.Ipc.Test.{id}";

        var received = new ConcurrentBag<string>();
        var allArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var primary = new SingleInstanceGuard(mutexName, pipeName);
        Assert.True(primary.TryAcquire());
        primary.StartServer(paths =>
        {
            foreach (var p in paths)
            {
                received.Add(p);
            }

            if (received.Count >= 2)
            {
                allArrived.TrySetResult();
            }
        });

        // Give the background pipe server a brief moment to bind the initial instance.
        await Task.Delay(50);

        using var secondaryA = new SingleInstanceGuard(mutexName, pipeName);
        using var secondaryB = new SingleInstanceGuard(mutexName, pipeName);
        Assert.False(secondaryA.TryAcquire());

        var forwards = await Task.WhenAll(
            Task.Run(() => secondaryA.ForwardToPrimary([track1])),
            Task.Run(() => secondaryB.ForwardToPrimary([track2])));

        Assert.All(forwards, Assert.True);
        await allArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(track1, received, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(track2, received, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void FileArgumentParser_ExtractAudioFiles_ToleratesInaccessibleSubfolder()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.CreateFolder("library");
        var readable = TestAudio.CreateWav(Path.Combine(root, "Demo Track 01.wav"), seconds: 1);
        var restrictedDir = Directory.CreateDirectory(Path.Combine(root, "restricted"));
        File.WriteAllText(Path.Combine(restrictedDir.FullName, "Demo Track 02.wav"), "dummy");

        FileSystemAccessRule? denyRule = null;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is not null)
            {
                denyRule = new FileSystemAccessRule(
                    identity.User,
                    FileSystemRights.ListDirectory,
                    InheritanceFlags.None,
                    PropagationFlags.None,
                    AccessControlType.Deny);
                var security = restrictedDir.GetAccessControl();
                security.AddAccessRule(denyRule);
                restrictedDir.SetAccessControl(security);
            }

            var extracted = FileArgumentParser.ExtractAudioFiles([root]);
            Assert.Contains(readable, extracted, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            if (denyRule is not null)
            {
                try
                {
                    var security = restrictedDir.GetAccessControl();
                    security.RemoveAccessRule(denyRule);
                    restrictedDir.SetAccessControl(security);
                }
                catch
                {
                    // Best-effort ACL restore before workspace cleanup.
                }
            }
        }
    }

    // ------------------------------------------------------------------
    // 11. AppHost early-shutdown resilience (null CoverImages + unloaded settings)
    // ------------------------------------------------------------------

    [Fact]
    public async Task AppHost_ShutdownBeforeInitialize_DoesNotThrowOrOverwriteSettings()
    {
        using var workspace = new TempWorkspace();
        var paths = new AppPaths(workspace.Combine("state"));
        paths.EnsureCreated();
        var setupLogger = new RecordingLogger();
        var setupSettings = new JsonSettingsService(paths, setupLogger);
        await setupSettings.LoadAsync();
        setupSettings.Current.Volume = 0.44;
        await setupSettings.SaveAsync();
        var originalJson = await File.ReadAllTextAsync(paths.SettingsFile);

        var host = new EchoGarage.App.AppHost(paths);
        // Shutdown before InitializeAsync: CoverImages is still null and Settings has not loaded.
        host.Shutdown();

        Assert.Equal(originalJson, await File.ReadAllTextAsync(paths.SettingsFile));
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private sealed class SilentMultichannelSampleProvider : ISampleProvider
    {
        private int _remainingSamples;

        public SilentMultichannelSampleProvider(int sampleRate, int channels, int frames)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
            _remainingSamples = frames * channels;
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            var toCopy = Math.Min(count, _remainingSamples);
            if (toCopy <= 0)
            {
                return 0;
            }

            Array.Clear(buffer, offset, toCopy);
            _remainingSamples -= toCopy;
            return toCopy;
        }
    }

    private sealed class FastCoverCache(string directory, string coverFile) : ICoverCache
    {
        public string CoversDirectory { get; } = directory;
        public string? Resolve(string? coverKey) => coverFile;
        public Task<string?> EnsureAsync(CoverRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(coverFile);
        public void Invalidate(string? coverKey) { }
        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RelocateAsync(string newRoot, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class GateCoverCache(string directory, string coverFile) : ICoverCache
    {
        private readonly TaskCompletionSource<string?> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivals;

        public string CoversDirectory { get; } = directory;
        public string? Resolve(string? coverKey) => coverFile;

        public async Task<string?> EnsureAsync(CoverRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _arrivals);
            return await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task WaitForArrivalsAsync(int expected, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (Volatile.Read(ref _arrivals) < expected && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }
        }

        public void Release() => _gate.TrySetResult(coverFile);
        public void Invalidate(string? coverKey) { }
        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RelocateAsync(string newRoot, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ThrowingStreamContent : HttpContent
    {
        public ThrowingStreamContent(string mediaType)
        {
            Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new IOException("Simulated network reset during body read.");

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new ThrowingReadStream());

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new ThrowingReadStream());

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        private sealed class ThrowingReadStream : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) =>
                throw new IOException("Simulated network reset during body read.");
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                ValueTask.FromException<int>(new IOException("Simulated network reset during body read."));
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
