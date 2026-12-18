using System.Text;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Audio;
using EchoGarage.Infrastructure.Caching;
using EchoGarage.Infrastructure.Configuration;
using EchoGarage.Infrastructure.Conversion;
using EchoGarage.Infrastructure.Cue;
using EchoGarage.Infrastructure.Data;
using EchoGarage.Infrastructure.Library;
using EchoGarage.Infrastructure.Logging;
using EchoGarage.Infrastructure.Tagging;

namespace EchoGarage.Tests;

public sealed class CueSheetTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private static string SampleCue() => """
        REM GENRE "Test Genre"
        REM DATE 2020
        PERFORMER "Demo Artist"
        TITLE "Demo Album"
        FILE "disc.wav" WAVE
          TRACK 01 AUDIO
            TITLE "Demo Track 01"
            PERFORMER "Demo Artist"
            INDEX 01 00:00:00
          TRACK 02 AUDIO
            TITLE "Demo Track 02"
            INDEX 00 00:00:50
            INDEX 01 00:01:00
          TRACK 03 AUDIO
            TITLE "Demo Track 03"
            INDEX 01 00:02:00
        """;

    [Fact]
    public void Parse_ReadsAlbumAndTrackMetadata()
    {
        var cuePath = _workspace.Combine("Album", "album.cue");
        var sheet = CueSheetParser.Parse(SampleCue(), cuePath);

        Assert.Equal(cuePath, sheet.Path);
        Assert.Equal("Demo Album", sheet.Title);
        Assert.Equal("Demo Artist", sheet.Performer);
        Assert.Equal("Test Genre", sheet.Genre);
        Assert.Equal(2020, sheet.Year);
        Assert.Equal(3, sheet.Tracks.Count);

        var first = sheet.Tracks[0];
        Assert.Equal(1, first.Number);
        Assert.Equal("Demo Track 01", first.Title);
        Assert.Equal(TimeSpan.Zero, first.Start);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(cuePath)!, "disc.wav"), first.FilePath, ignoreCase: true);

        var second = sheet.Tracks[1];
        Assert.Equal(TimeSpan.FromSeconds(1), second.Start);
        Assert.Equal(666, (int)Math.Round(second.PregapStart!.Value.TotalMilliseconds));
        Assert.Equal(TimeSpan.FromSeconds(1), first.End);

        var third = sheet.Tracks[2];
        Assert.Equal(TimeSpan.FromSeconds(2), third.Start);
        Assert.Null(third.End);
    }

    [Fact]
    public void Parse_SupportsMultipleFiles()
    {
        var text = """
            FILE "a.wav" WAVE
              TRACK 01 AUDIO
                INDEX 01 00:00:00
            FILE "b.wav" WAVE
              TRACK 02 AUDIO
                INDEX 01 00:00:00
            """;

        var sheet = CueSheetParser.Parse(text, _workspace.Combine("multi.cue"));

        Assert.Equal(2, sheet.Tracks.Count);
        Assert.EndsWith("a.wav", sheet.Tracks[0].FilePath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("b.wav", sheet.Tracks[1].FilePath, StringComparison.OrdinalIgnoreCase);
        Assert.Null(sheet.Tracks[0].End);
        Assert.Null(sheet.Tracks[1].End);
    }

    [Fact]
    public void Parse_RejectsSheetWithoutTracks()
    {
        var error = Assert.Throws<FormatException>(() =>
            CueSheetParser.Parse("TITLE \"No tracks\"\n", _workspace.Combine("empty.cue")));
        Assert.Contains("TRACK", error.Message);
    }

    [Fact]
    public void MediaPath_RoundTripsCueIdentity()
    {
        var cuePath = _workspace.Combine("Album", "album.cue");
        var storage = MediaPath.ComposeCuePath(cuePath, 3);

        Assert.True(MediaPath.IsCuePath(storage));
        Assert.True(MediaPath.TryParseCuePath(storage, out var parsedCue, out var number));
        Assert.Equal(Path.GetFullPath(cuePath), parsedCue, ignoreCase: true);
        Assert.Equal(3, number);

        Assert.False(MediaPath.TryParseCuePath(cuePath, out _, out _));
        Assert.Equal(cuePath, MediaPath.GetContainerPath(cuePath));
        Assert.Equal(parsedCue, MediaPath.GetContainerPath(storage));
        Assert.Equal("album.cue • 03", MediaPath.DisplayFileName(storage));
        Assert.Equal("03.wav", MediaPath.DisplayFileName(Path.Combine(testPathRoot, "03.wav")));
    }

    private static readonly string testPathRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "echogarage-mediapath"));

    [Fact]
    public void PathUtil_TreatsCueStoragePathAsSupportedButNormalizesMarker()
    {
        var cuePath = _workspace.Combine("Album", "album.cue");
        var storage = MediaPath.ComposeCuePath(cuePath, 1);

        Assert.True(PathUtil.IsCueSheet(cuePath));
        Assert.True(PathUtil.IsSupportedAudio(cuePath));
        Assert.True(PathUtil.IsSupportedAudio(storage));
        Assert.Equal(storage, PathUtil.Normalize(storage + "\"").TrimEnd('"'));
        Assert.Equal("CUE", PathUtil.ExtensionDisplay(storage));
    }

    [Fact]
    public async Task Scan_ExpandsCueAndSkipsReferencedAudio()
    {
        var (library, scanner, cueSheets, folderPath) = CreateLibrary();
        var audio = TestAudio.CreateWav(Path.Combine(folderPath, "disc.wav"), seconds: 4);
        var cue = Path.Combine(folderPath, "album.cue");
        await File.WriteAllTextAsync(cue, SampleCue());

        var folder = await library.AddFolderAsync(folderPath);
        var result = await scanner.ScanFolderAsync(folder);

        Assert.Equal(3, result.Added);
        Assert.Equal(0, result.Failed);

        var tracks = await library.GetLibraryTracksAsync();
        Assert.Equal(3, tracks.Count);
        Assert.All(tracks, t => Assert.True(MediaPath.IsCuePath(t.Path)));
        Assert.DoesNotContain(tracks, t => string.Equals(t.Path, audio, StringComparison.OrdinalIgnoreCase));
        Assert.Equal([1, 2, 3], tracks.OrderBy(t => t.TrackNumber).Select(t => t.TrackNumber).ToArray());
        Assert.All(tracks, t => Assert.Equal("Demo Album", t.Album));
        Assert.All(tracks, t => Assert.Equal("WAV", t.Codec));
        Assert.All(tracks, t => Assert.True(t.DurationMs > 0));

        var expectedLastMs = 2000;
        var last = tracks.Single(t => t.TrackNumber == 3);
        Assert.InRange(last.DurationMs, expectedLastMs - 300, expectedLastMs + 100);
        Assert.InRange(tracks.Single(t => t.TrackNumber == 2).DurationMs, 900, 1100);
    }

    [Fact]
    public async Task Scan_SkipsUnchangedCueAndReindexesWhenSheetChanges()
    {
        var (library, scanner, cueSheets, folderPath) = CreateLibrary();
        TestAudio.CreateWav(Path.Combine(folderPath, "disc.wav"), seconds: 4);
        var cue = Path.Combine(folderPath, "album.cue");
        await File.WriteAllTextAsync(cue, SampleCue());

        var folder = await library.AddFolderAsync(folderPath);
        await scanner.ScanFolderAsync(folder);
        var second = await scanner.ScanFolderAsync(folder);

        Assert.Equal(0, second.Added);
        Assert.Equal(3, second.Skipped);

        var oldPath = MediaPath.ComposeCuePath(cue, 1);
        await File.WriteAllTextAsync(cue, SampleCue().Replace("Demo Track 01", "Renamed Track 01"));
        File.SetLastWriteTimeUtc(cue, DateTime.UtcNow.AddMinutes(1));
        cueSheets.Invalidate(cue);

        var third = await scanner.ScanFolderAsync(folder);
        Assert.Equal(3, third.Added);
        var first = await library.GetTrackByPathAsync(oldPath);
        Assert.NotNull(first);
        Assert.Equal("Renamed Track 01", first!.Title);
    }

    [Fact]
    public async Task Scan_RebuildsWhenReferencedAudioChanges()
    {
        var (library, scanner, cueSheets, folderPath) = CreateLibrary();
        var audio = TestAudio.CreateWav(Path.Combine(folderPath, "disc.wav"), seconds: 4);
        var cue = Path.Combine(folderPath, "album.cue");
        await File.WriteAllTextAsync(cue, SampleCue());

        var folder = await library.AddFolderAsync(folderPath);
        await scanner.ScanFolderAsync(folder);
        var skipped = await scanner.ScanFolderAsync(folder);
        Assert.Equal(3, skipped.Skipped);

        // Re-ripping replaces the audio without touching the cue sheet; track durations must refresh.
        TestAudio.CreateWav(audio, seconds: 6);
        File.SetLastWriteTimeUtc(audio, DateTime.UtcNow.AddMinutes(1));
        cueSheets.Invalidate(cue);

        var rebuilt = await scanner.ScanFolderAsync(folder);

        Assert.Equal(3, rebuilt.Added);
        var tracks = await library.GetLibraryTracksAsync();
        var last = tracks.Single(t => t.TrackNumber == 3);
        Assert.InRange(last.DurationMs, 3700, 4100);
    }

    [Fact]
    public async Task Scan_WhenCueDeleted_AudioBecomesStandaloneTrack()
    {
        var (library, scanner, _, folderPath) = CreateLibrary();
        TestAudio.CreateWav(Path.Combine(folderPath, "disc.wav"), seconds: 4);
        var cue = Path.Combine(folderPath, "album.cue");
        await File.WriteAllTextAsync(cue, SampleCue());

        var folder = await library.AddFolderAsync(folderPath);
        await scanner.ScanFolderAsync(folder);
        Assert.Equal(3, await library.GetLibraryTrackCountAsync());

        File.Delete(cue);
        var result = await scanner.ScanFolderAsync(folder);

        Assert.Equal(1, result.Added);
        Assert.Equal(3, result.Removed);
        var tracks = await library.GetLibraryTracksAsync();
        var single = Assert.Single(tracks);
        Assert.False(MediaPath.IsCuePath(single.Path));
        Assert.EndsWith("disc.wav", single.Path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Registry_FindsSiblingCueForAudioEvenWhenAudioIsMissing()
    {
        var (_, _, cueSheets, folderPath) = CreateLibrary();
        var audio = TestAudio.CreateWav(Path.Combine(folderPath, "disc.wav"), seconds: 2);
        var cue = Path.Combine(folderPath, "album.cue");
        await File.WriteAllTextAsync(cue, SampleCue());

        var referenced = cueSheets.FindCueSheetsForAudio(audio);
        Assert.Equal(Path.GetFullPath(cue), Path.GetFullPath(Assert.Single(referenced)), ignoreCase: true);
        Assert.True(cueSheets.IsAudioReferencedByCue(audio));

        File.Delete(audio);
        Assert.NotEmpty(cueSheets.FindCueSheetsForAudio(audio));
    }

    [Fact]
    public async Task Scan_InvalidCue_FallsBackToAudioFiles()
    {
        var (library, scanner, _, folderPath) = CreateLibrary();
        TestAudio.CreateWav(Path.Combine(folderPath, "disc.wav"), seconds: 1);
        await File.WriteAllTextAsync(Path.Combine(folderPath, "broken.cue"), "TITLE \"Broken\"\n");

        var folder = await library.AddFolderAsync(folderPath);
        var result = await scanner.ScanFolderAsync(folder);

        Assert.Equal(1, result.Added);
        var track = Assert.Single(await library.GetLibraryTracksAsync());
        Assert.False(MediaPath.IsCuePath(track.Path));
    }

    [Fact]
    public async Task SegmentReader_ReadsOnlyTheTrackRange()
    {
        var folder = _workspace.CreateFolder("segments");
        TestAudio.CreateWav(Path.Combine(folder, "disc.wav"), seconds: 4);
        var cue = Path.Combine(folder, "album.cue");
        await File.WriteAllTextAsync(cue, SampleCue());
        var registry = new CueSheetRegistry(new FileLogger(CreatePaths()));
        var storage = MediaPath.ComposeCuePath(cue, 2);

        using var reader = AudioReaderFactory.Create(storage, registry);

        Assert.InRange(reader.TotalTime.TotalMilliseconds, 900, 1100);
        Assert.Equal(TimeSpan.Zero, reader.CurrentTime);

        var buffer = new float[4800];
        var totalSamples = 0L;
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            totalSamples += read;
            Assert.True(totalSamples < reader.WaveFormat.SampleRate * reader.WaveFormat.Channels * 2L,
                "Segment reader must stop at track boundary instead of reading the entire file.");
        }

        var readSeconds = (double)totalSamples / (reader.WaveFormat.SampleRate * reader.WaveFormat.Channels);
        Assert.InRange(readSeconds, 0.9, 1.15);

        // Seeking back inside the segment should allow reading the tail only.
        reader.CurrentTime = TimeSpan.FromMilliseconds(500);
        var tailSamples = 0L;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            tailSamples += read;
        }

        var tailSeconds = (double)tailSamples / (reader.WaveFormat.SampleRate * reader.WaveFormat.Channels);
        Assert.InRange(tailSeconds, 0.4, 0.65);
    }

    [Fact]
    public void Parse_SupportsTabsQuotedTypeKeywordAndUncPath()
    {
        var text =
            "TITLE\t\"Demo Album\"\n" +
            "FILE\t\"Demo Disc WAVE\"\tWAVE\n" +
            "\tTRACK\t01\tAUDIO\n" +
            "\t\tTITLE\t\"Demo Track 01\"\n" +
            "\t\tINDEX\t01\t00:00:00\n" +
            "FILE\t\"\\\\demo-host\\music\\disc2.wav\"\tWAVE\n" +
            "\tTRACK\t02\tAUDIO\n" +
            "\t\tINDEX\t01\t00:00:00\n";

        var cuePath = _workspace.Combine("Album", "tabs.cue");
        var sheet = CueSheetParser.Parse(text, cuePath);

        Assert.Equal("Demo Album", sheet.Title);
        Assert.Equal(2, sheet.Tracks.Count);
        Assert.EndsWith("Demo Disc WAVE", sheet.Tracks[0].FilePath, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(@"\\demo-host\music\disc2.wav", sheet.Tracks[1].FilePath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_SkipsNonAudioDataTrackWithoutCorruptingAlbumTitle()
    {
        var text = """
            TITLE "Demo Mixed Album"
            FILE "disc.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Demo Track 01"
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "Demo Track 02"
                INDEX 01 00:01:00
              TRACK 03 MODE1/2352
                TITLE "Data Track Should Not Overwrite Album"
                INDEX 01 00:02:00
            """;

        var sheet = CueSheetParser.Parse(text, _workspace.Combine("mixed.cue"));

        Assert.Equal("Demo Mixed Album", sheet.Title);
        Assert.Equal(2, sheet.Tracks.Count);
        Assert.Equal(TimeSpan.FromSeconds(2), sheet.Tracks[1].End);
    }

    [Fact]
    public void Parse_MissingIndexCapsPreviousEndAndResetsMultiFileCursor()
    {
        var text = """
            FILE "a.wav" WAVE
              TRACK 01 AUDIO
                INDEX 01 00:01:00
              TRACK 02 AUDIO
                TITLE "Missing Index"
            FILE "b.wav" WAVE
              TRACK 03 AUDIO
                TITLE "Second File Missing Index"
            """;

        var sheet = CueSheetParser.Parse(text, _workspace.Combine("cap.cue"));

        Assert.Equal(3, sheet.Tracks.Count);
        Assert.Equal(TimeSpan.FromSeconds(1), sheet.Tracks[0].End);
        Assert.Equal(TimeSpan.Zero, sheet.Tracks[2].Start);
    }

    [Fact]
    public async Task Registry_DecodesGbkAndShiftJisCueSheetsCorrectly()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var folder = _workspace.CreateFolder("encodings");
        var registry = new CueSheetRegistry(new FileLogger(CreatePaths()));

        var gbkText = """
            PERFORMER "演示艺术家"
            TITLE "测试中文专辑：第一乐章、第二乐章、尾声"
            FILE "disc.wav" WAVE
              TRACK 01 AUDIO
                TITLE "演示曲目：清晨的微风"
                INDEX 01 00:00:00
            """;
        var gbkCue = Path.Combine(folder, "gbk.cue");
        await File.WriteAllBytesAsync(gbkCue, Encoding.GetEncoding(936).GetBytes(gbkText));

        var parsedGbk = registry.TryLoad(gbkCue, out var gbkError);
        Assert.Null(gbkError);
        Assert.NotNull(parsedGbk);
        Assert.Equal("测试中文专辑：第一乐章、第二乐章、尾声", parsedGbk!.Title);
        Assert.Equal("演示曲目：清晨的微风", parsedGbk.Tracks[0].Title);

        var sjisText = """
            PERFORMER "デモアーティスト"
            TITLE "デモアルバムのタイトル"
            FILE "disc.wav" WAVE
              TRACK 01 AUDIO
                TITLE "テスト曲のメロディー"
                INDEX 01 00:00:00
            """;
        var sjisCue = Path.Combine(folder, "sjis.cue");
        await File.WriteAllBytesAsync(sjisCue, Encoding.GetEncoding(932).GetBytes(sjisText));

        var parsedSjis = registry.TryLoad(sjisCue, out var sjisError);
        Assert.Null(sjisError);
        Assert.NotNull(parsedSjis);
        Assert.Equal("デモアルバムのタイトル", parsedSjis!.Title);
        Assert.Equal("テスト曲のメロディー", parsedSjis.Tracks[0].Title);
    }

    [Fact]
    public async Task Registry_FindsParentCueSheetForSubdirectoryAudio()
    {
        var (_, _, cueSheets, folderPath) = CreateLibrary();
        var subDir = Directory.CreateDirectory(Path.Combine(folderPath, "audio")).FullName;
        var audio = TestAudio.CreateWav(Path.Combine(subDir, "disc.wav"), seconds: 2);
        var cue = Path.Combine(folderPath, "album.cue");
        await File.WriteAllTextAsync(cue, SampleCue().Replace("\"disc.wav\"", "\"audio\\disc.wav\""));

        var found = cueSheets.FindCueSheetsForAudio(audio);
        Assert.Equal(Path.GetFullPath(cue), Path.GetFullPath(Assert.Single(found)), ignoreCase: true);
        Assert.True(cueSheets.IsAudioReferencedByCue(audio));
    }

    [Fact]
    public async Task Registry_DoesNotCacheTransientIoLockFailure()
    {
        var folder = _workspace.CreateFolder("locked");
        var cue = Path.Combine(folder, "album.cue");
        await File.WriteAllTextAsync(cue, SampleCue());
        var registry = new CueSheetRegistry(new FileLogger(CreatePaths()));

        using (new FileStream(cue, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(registry.TryLoad(cue, out var lockError));
            Assert.NotNull(lockError);
        }

        // Lock released without modifying file stamp: next TryLoad must succeed.
        var sheet = registry.TryLoad(cue, out var error);
        Assert.Null(error);
        Assert.NotNull(sheet);
        Assert.Equal(3, sheet!.Tracks.Count);
    }

    [Fact]
    public async Task IndexFiles_ExcludesCueCoveredAudioAndOrdersDoubleDigitTracks()
    {
        var (_, scanner, _, folderPath) = CreateLibrary();
        var audio = TestAudio.CreateWav(Path.Combine(folderPath, "disc.wav"), seconds: 15);
        var sb = new StringBuilder();
        sb.AppendLine("TITLE \"Demo 12 Track Album\"");
        sb.AppendLine("FILE \"disc.wav\" WAVE");
        for (var i = 1; i <= 12; i++)
        {
            sb.AppendLine($"  TRACK {i:00} AUDIO");
            sb.AppendLine($"    TITLE \"Demo Track {i:00}\"");
            sb.AppendLine($"    INDEX 01 00:{i - 1:00}:00");
        }

        var cue = Path.Combine(folderPath, "album.cue");
        await File.WriteAllTextAsync(cue, sb.ToString());

        var indexed = await scanner.IndexFilesAsync([cue, audio], inLibrary: false);

        Assert.Equal(12, indexed.Count);
        Assert.All(indexed, t => Assert.True(MediaPath.IsCuePath(t.Path)));
        Assert.Equal(Enumerable.Range(1, 12).ToArray(), indexed.Select(t => t.TrackNumber).ToArray());
        Assert.EndsWith("|cue:01", indexed[0].Path, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("|cue:12", indexed[11].Path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Scan_ReindexesWhenCueReplacedWithOlderTimestampThanAudio()
    {
        var (library, scanner, _, folderPath) = CreateLibrary();
        var audio = TestAudio.CreateWav(Path.Combine(folderPath, "disc.wav"), seconds: 4);
        var cue = Path.Combine(folderPath, "album.cue");
        await File.WriteAllTextAsync(cue, SampleCue());

        var audioTime = DateTime.UtcNow.AddHours(2);
        var initialCueTime = audioTime.AddMinutes(-30);
        File.SetLastWriteTimeUtc(audio, audioTime);
        File.SetLastWriteTimeUtc(cue, initialCueTime);

        var folder = await library.AddFolderAsync(folderPath);
        await scanner.ScanFolderAsync(folder);

        // Overwrite .cue with a different title whose mtime is still older than the audio file.
        await File.WriteAllTextAsync(cue, SampleCue().Replace("Demo Track 01", "Updated Track 01"));
        File.SetLastWriteTimeUtc(cue, audioTime.AddMinutes(-10));

        var rescan = await scanner.ScanFolderAsync(folder);
        Assert.Equal(1, rescan.Added);
        var track = await library.GetTrackByPathAsync(MediaPath.ComposeCuePath(cue, 1));
        Assert.NotNull(track);
        Assert.Equal("Updated Track 01", track!.Title);
    }

    [Fact]
    public async Task PlaylistCleanup_PreservesValidCueTracksAndRemovesDeletedCue()
    {
        var paths = CreatePaths();
        var logger = new FileLogger(paths);
        var database = new SqliteDatabase(paths, logger);
        var library = new SqliteLibraryRepository(database, logger);
        await library.InitializeAsync();
        var cueSheets = new CueSheetRegistry(logger);
        var resolver = new MediaResolver(cueSheets);
        var playlists = new SqlitePlaylistRepository(database, logger, resolver);
        await playlists.EnsureDefaultsAsync();
        var scanner = new LibraryScanner(library, new TagLibTagService(logger), logger, cueSheets);

        var folderPath = _workspace.CreateFolder("pl-cleanup");
        TestAudio.CreateWav(Path.Combine(folderPath, "disc.wav"), seconds: 4);
        var validCue = Path.Combine(folderPath, "valid.cue");
        var missingCue = Path.Combine(folderPath, "missing.cue");
        await File.WriteAllTextAsync(validCue, SampleCue());
        await File.WriteAllTextAsync(missingCue, SampleCue());

        var validTracks = await scanner.IndexFilesAsync([validCue], inLibrary: false);
        var missingTracks = await scanner.IndexFilesAsync([missingCue], inLibrary: false);
        var playlist = await playlists.CreatePlaylistAsync("CUE Test", PlaylistKind.Normal, null);
        await playlists.AddPlaylistItemsAsync(playlist.Id, validTracks.Concat(missingTracks).ToList());

        File.Delete(missingCue);
        cueSheets.Invalidate(missingCue);

        var removed = await playlists.RemoveMissingPlaylistItemsAsync(playlist.Id);

        Assert.Equal(3, removed);
        var remaining = await playlists.GetPlaylistTracksAsync(playlist);
        Assert.Equal(3, remaining.Count);
        Assert.All(remaining, t => Assert.StartsWith(validCue, t.Path, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WaveformCache_InvalidatesCueTrackWhenCueChangesOffline()
    {
        var folder = _workspace.CreateFolder("wf-cue");
        var audio = TestAudio.CreateWav(Path.Combine(folder, "disc.wav"), seconds: 4);
        var cue = Path.Combine(folder, "album.cue");
        await File.WriteAllTextAsync(cue, SampleCue());
        var logger = new FileLogger(CreatePaths());
        var registry = new CueSheetRegistry(logger);
        var storage = MediaPath.ComposeCuePath(cue, 2);

        WaveformSourceStamp? ResolveStamp(string path)
        {
            if (!registry.TryResolve(path, out var resolved) || resolved is null)
            {
                return null;
            }

            var audioInfo = new FileInfo(resolved.AudioPath);
            var cueInfo = new FileInfo(resolved.Sheet.Path);
            if (!audioInfo.Exists || !cueInfo.Exists)
            {
                return null;
            }

            var length = audioInfo.Length ^ (cueInfo.Length * 31L) ^
                         (resolved.Track.Start.Ticks * 397L) ^ (resolved.Duration.Ticks * 17L);
            var ticks = audioInfo.LastWriteTimeUtc.Ticks ^ (cueInfo.LastWriteTimeUtc.Ticks * 31L);
            return new WaveformSourceStamp(length, ticks);
        }

        var cache = new FileWaveformCache(_workspace.Combine("wf-cache"), logger, sourceStampResolver: ResolveStamp);
        var analyzer = new WaveformAnalyzer(cueSheets: registry);
        var peaks = await analyzer.AnalyzeAsync(storage);
        await cache.SaveAsync(storage, peaks);
        Assert.NotNull(await cache.TryLoadAsync(storage));

        // Offline .cue edit changes track 2 start while audio file is untouched.
        await File.WriteAllTextAsync(cue, SampleCue().Replace("INDEX 01 00:01:00", "INDEX 01 00:01:25"));
        File.SetLastWriteTimeUtc(cue, DateTime.UtcNow.AddMinutes(2));

        Assert.Null(await cache.TryLoadAsync(storage));
    }

    [Fact]
    public async Task BpmService_CueTrackSupportsLocalManualBpmAndRejectsWriteToFile()
    {
        var paths = CreatePaths();
        var logger = new FileLogger(paths);
        var database = new SqliteDatabase(paths, logger);
        await database.InitializeAsync();
        var bpmCache = new SqliteBpmCache(database, logger);
        var cueSheets = new CueSheetRegistry(logger);
        var resolver = new MediaResolver(cueSheets);
        var tagService = new TagLibTagService(logger);
        var analyzer = new OnnxBeatThisBpmAnalyzer(new BpmModelLocator(paths), () => new BpmSettings(), logger);
        using var bpmService = new BpmService(analyzer, bpmCache, tagService, () => new BpmSettings(), logger, resolver);

        var folder = _workspace.CreateFolder("bpm-cue");
        TestAudio.CreateWav(Path.Combine(folder, "disc.wav"), seconds: 4);
        var cue = Path.Combine(folder, "album.cue");
        await File.WriteAllTextAsync(cue, SampleCue());
        var storage = MediaPath.ComposeCuePath(cue, 2);

        var saved = await bpmService.SaveManualAsync(storage, 128.0, writeToFile: false);
        Assert.Equal(BpmSource.CachedManual, saved.Source);
        Assert.Equal(128.0, saved.EffectiveBpm);

        var loaded = await bpmService.GetDisplayStateAsync(storage, knownDurationMs: 1000);
        Assert.Equal(BpmSource.CachedManual, loaded.Source);
        Assert.Equal(128.0, loaded.EffectiveBpm);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            bpmService.SaveManualAsync(storage, 128.0, writeToFile: true));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            bpmService.MeasureAsync(storage));
    }

    [Fact]
    public void Track_FormatDisplay_UsesCueDisplayWhenCodecEmpty()
    {
        var storage = MediaPath.ComposeCuePath(_workspace.Combine("Album", "album.cue"), 2);
        var track = new Track { Path = storage };
        Assert.Equal("CUE", track.FormatDisplay);
    }

    [Fact]
    public void ConversionNaming_UsesCueTrackStemAndContainerFolder()
    {
        var cuePath = _workspace.Combine("Album", "album.cue");
        var track = new Track
        {
            Path = MediaPath.ComposeCuePath(cuePath, 2),
            Title = "Demo Track 02",
            Artist = "Demo Artist",
            Album = "Demo Album",
            TrackNumber = 2,
        };
        var byFileName = new ConversionPreset
        {
            Format = ConversionFormat.Flac,
            OutputMode = ConversionOutputMode.SourceFolder,
            FileNameTemplate = "%filename%",
        };

        var output = ConversionNaming.TryResolveOutputPath(byFileName, track);
        Assert.NotNull(output);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(cuePath)!, "album - 02.flac"), output, ignoreCase: true);
    }

    [Fact]
    public void ConversionPlanner_NeverOverwritesBackingCueAudioFile()
    {
        var folder = _workspace.CreateFolder("conv-plan");
        var cuePath = Path.Combine(folder, "album.cue");
        var audioPath = Path.Combine(folder, "disc.wav");
        TestAudio.CreateWav(audioPath, seconds: 2);

        var track = new Track
        {
            Path = MediaPath.ComposeCuePath(cuePath, 1),
            Title = "disc",
            Album = "disc",
            TrackNumber = 1,
        };
        var preset = new ConversionPreset
        {
            Format = ConversionFormat.Wav,
            OutputMode = ConversionOutputMode.SourceFolder,
            FileNameTemplate = "%album%",
            ConflictPolicy = ConversionConflictPolicy.Overwrite,
        };

        var plan = ConversionPlanner.Plan([track], preset, File.Exists, _ => audioPath);

        var item = Assert.Single(plan.Items);
        Assert.False(item.Skipped);
        Assert.False(ConversionNaming.PathsEqual(item.OutputPath, audioPath));
        Assert.Equal(Path.Combine(folder, "disc (2).wav"), item.OutputPath, ignoreCase: true);
    }

    [Fact]
    public async Task AudioConverter_ConvertsSingleCueTrackToWavWithSegmentDurationTagsAndCover()
    {
        var paths = CreatePaths();
        var logger = new FileLogger(paths);
        var tagService = new TagLibTagService(logger);
        var registry = new CueSheetRegistry(logger);
        var converter = new AudioConverter(tagService, logger, paths, registry);

        var folder = _workspace.CreateFolder("conv-wav");
        var audio = TestAudio.CreateWav(Path.Combine(folder, "disc.wav"), seconds: 4);
        var cue = Path.Combine(folder, "album.cue");
        await File.WriteAllTextAsync(cue, SampleCue());
        await File.WriteAllBytesAsync(Path.Combine(folder, "cover.png"), TestAudio.CoverBytes());

        var track2Path = MediaPath.ComposeCuePath(cue, 2);
        var track3Path = MediaPath.ComposeCuePath(cue, 3);
        Assert.Equal(44100, converter.TryProbeSampleRate(track2Path));

        var preset = new ConversionPreset
        {
            Format = ConversionFormat.Wav,
            BitDepth = ConversionBitDepth.Source,
            CopyTags = true,
            CopyCover = true,
        };

        var out2 = Path.Combine(folder, "track02.wav");
        var result2 = await converter.ConvertAsync(
            new ConversionRequest(track2Path, out2, preset, new ConversionEncoderPaths()),
            progress: null);
        Assert.True(result2.Success, result2.Error);
        Assert.True(File.Exists(out2));

        var tags2 = tagService.Read(out2, includeCover: true);
        Assert.InRange(tags2.DurationMs, 900, 1100);
        Assert.Equal("Demo Track 02", tags2.Title);
        Assert.Equal("Demo Artist", tags2.Artist);
        Assert.Equal("Demo Album", tags2.Album);
        Assert.Equal("Test Genre", tags2.Genre);
        Assert.Equal(2020, tags2.Year);
        Assert.Equal(2, tags2.TrackNumber);
        Assert.NotNull(tags2.CoverBytes);
        Assert.NotEmpty(tags2.CoverBytes!);

        // Last track (End == null) should decode cleanly through EOF (2s..4s => ~2s).
        var out3 = Path.Combine(folder, "track03.wav");
        var result3 = await converter.ConvertAsync(
            new ConversionRequest(track3Path, out3, preset, new ConversionEncoderPaths()),
            progress: null);
        Assert.True(result3.Success, result3.Error);
        var tags3 = tagService.Read(out3, includeCover: false);
        Assert.InRange(tags3.DurationMs, 1850, 2150);
        Assert.Equal("Demo Track 03", tags3.Title);
        Assert.Equal(3, tags3.TrackNumber);

        // Defense-in-depth: refuse to overwrite the backing album audio file directly.
        var overwriteAttempt = await converter.ConvertAsync(
            new ConversionRequest(track2Path, audio, preset, new ConversionEncoderPaths()),
            progress: null);
        Assert.False(overwriteAttempt.Success);
    }

    [Fact]
    public async Task AudioConverter_ConvertsSingleCueTrackToFlacWithTagsAndCover()
    {
        var flacPath = TestTools.ResolveTool("flac.exe");
        if (flacPath is null)
        {
            Assert.Skip("tools\\flac.exe is not available.");
        }

        var paths = CreatePaths();
        var logger = new FileLogger(paths);
        var tagService = new TagLibTagService(logger);
        var registry = new CueSheetRegistry(logger);
        var converter = new AudioConverter(tagService, logger, paths, registry);

        var folder = _workspace.CreateFolder("conv-flac");
        TestAudio.CreateWav(Path.Combine(folder, "disc.wav"), seconds: 4);
        var cue = Path.Combine(folder, "album.cue");
        await File.WriteAllTextAsync(cue, SampleCue());
        await File.WriteAllBytesAsync(Path.Combine(folder, "cover.png"), TestAudio.CoverBytes());

        var track2Path = MediaPath.ComposeCuePath(cue, 2);
        var outputFlac = Path.Combine(folder, "track02.flac");
        var preset = new ConversionPreset
        {
            Format = ConversionFormat.Flac,
            Quality = 5,
            BitDepth = ConversionBitDepth.Source,
            CopyTags = true,
            CopyCover = true,
        };
        var encoders = new ConversionEncoderPaths { FlacPath = flacPath };

        var result = await converter.ConvertAsync(
            new ConversionRequest(track2Path, outputFlac, preset, encoders),
            progress: null);

        Assert.True(result.Success, result.Error);
        Assert.True(File.Exists(outputFlac));
        var tags = tagService.Read(outputFlac, includeCover: true);
        Assert.InRange(tags.DurationMs, 900, 1100);
        Assert.Equal("Demo Track 02", tags.Title);
        Assert.Equal("Demo Artist", tags.Artist);
        Assert.Equal("Demo Album", tags.Album);
        Assert.Equal(2020, tags.Year);
        Assert.Equal(2, tags.TrackNumber);
        Assert.NotNull(tags.CoverBytes);
        Assert.NotEmpty(tags.CoverBytes!);
    }

    [Fact]
    public async Task FlacCue_SegmentReaderWaveformAndConversion_ReadExactTrackOffsetNotTrackOne()
    {
        var flacPath = TestTools.ResolveTool("flac.exe");
        if (flacPath is null)
        {
            Assert.Skip("tools\\flac.exe is not available.");
        }

        // Build a 36 s WAV with unmistakable amplitude signatures across 3 tracks, then encode
        // to FLAC with default 10 s SEEKTABLE (0s, 10s, 20s, 30s):
        //   00..15 s (Track 1): first 7.5 s quiet (0.05), second 7.5 s loud (0.85)
        //   15..25 s (Track 2): constant medium (0.40) -> starts 5 s past the 10 s seektable entry!
        //   25..36 s (Track 3): first 5.5 s loud (0.85), second 5.5 s quiet (0.05) -> starts 5 s past 20 s!
        var folder = _workspace.CreateFolder("flac-cue-seek");
        var sourceWav = Path.Combine(folder, "source.wav");
        var flacFile = Path.Combine(folder, "album.flac");
        CreateSegmentedSineWav(sourceWav, sampleRate: 44100, [
            (7.5, 440.0, 0.05f),
            (7.5, 440.0, 0.85f),
            (10.0, 660.0, 0.40f),
            (5.5, 880.0, 0.85f),
            (5.5, 880.0, 0.05f),
        ]);

        var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = flacPath,
            Arguments = $"-f -s \"{sourceWav}\" -o \"{flacFile}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        Assert.NotNull(process);
        await process!.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        File.Delete(sourceWav);

        var cue = Path.Combine(folder, "album.cue");
        await File.WriteAllTextAsync(cue, """
            PERFORMER "Demo Artist"
            TITLE "Demo FLAC CUE Album"
            FILE "album.flac" WAVE
              TRACK 01 AUDIO
                TITLE "Demo Track 01"
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "Demo Track 02"
                INDEX 01 00:15:00
              TRACK 03 AUDIO
                TITLE "Demo Track 03"
                INDEX 01 00:25:00
            """);

        var paths = CreatePaths();
        var logger = new FileLogger(paths);
        var registry = new CueSheetRegistry(logger);
        var track1Path = MediaPath.ComposeCuePath(cue, 1);
        var track2Path = MediaPath.ComposeCuePath(cue, 2);
        var track3Path = MediaPath.ComposeCuePath(cue, 3);

        // 1. Playback reader: opening Track 2 / Track 3 with NO prior seek must read their own audio,
        //    not Track 1 (0.05) and not the preceding 10 s / 20 s seektable entry.
        Assert.InRange(ReadInitialPeak(track1Path, registry), 0.02f, 0.12f);
        Assert.InRange(ReadInitialPeak(track2Path, registry), 0.30f, 0.50f);
        Assert.InRange(ReadInitialPeak(track3Path, registry), 0.72f, 0.95f);

        // 2. Waveform analyzer: Track 1 starts quiet & ends loud, whereas Track 3 starts loud & ends quiet.
        var analyzer = new WaveformAnalyzer(cueSheets: registry);
        var peaks1 = await analyzer.AnalyzeAsync(track1Path);
        var peaks3 = await analyzer.AnalyzeAsync(track3Path);
        var t1FirstHalf = peaks1.Height.Take(peaks1.ColumnCount / 3).Average(b => (double)b);
        var t1SecondHalf = peaks1.Height.Skip(peaks1.ColumnCount * 2 / 3).Average(b => (double)b);
        var t3FirstHalf = peaks3.Height.Take(peaks3.ColumnCount / 3).Average(b => (double)b);
        var t3SecondHalf = peaks3.Height.Skip(peaks3.ColumnCount * 2 / 3).Average(b => (double)b);
        Assert.True(t1SecondHalf > t1FirstHalf + 20,
            $"Track 1 waveform should rise (first={t1FirstHalf:F1}, second={t1SecondHalf:F1}).");
        Assert.True(t3FirstHalf > t3SecondHalf + 20,
            $"Track 3 waveform should fall (first={t3FirstHalf:F1}, second={t3SecondHalf:F1}).");

        // 3. Single-track conversion of Track 2 from FLAC+CUE must output ~10 s of Track 2 audio (peak ~0.40).
        var tagService = new TagLibTagService(logger);
        var converter = new AudioConverter(tagService, logger, paths, registry);
        var outTrack2 = Path.Combine(folder, "converted-track02.wav");
        var convResult = await converter.ConvertAsync(
            new ConversionRequest(
                track2Path,
                outTrack2,
                new ConversionPreset { Format = ConversionFormat.Wav, CopyTags = true, CopyCover = false },
                new ConversionEncoderPaths()),
            progress: null);
        Assert.True(convResult.Success, convResult.Error);
        var outTags = tagService.Read(outTrack2, includeCover: false);
        Assert.InRange(outTags.DurationMs, 9500, 10500);
        Assert.Equal("Demo Track 02", outTags.Title);
        Assert.InRange(ReadInitialPeak(outTrack2, registry), 0.30f, 0.50f);
    }

    [Fact]
    public async Task FlacCue_RepeatedSeeksForwardBackwardAndToZero_RemainSampleAccurate()
    {
        var flacPath = TestTools.ResolveTool("flac.exe");
        if (flacPath is null)
        {
            Assert.Skip("tools\\flac.exe is not available.");
        }

        // Build a 45 s FLAC with unmistakable amplitude steps inside Track 3 (25..45 s):
        //   00..15 s (Track 1): 0.08
        //   15..25 s (Track 2): 0.35
        //   25..30 s (Track 3, 00..05 s): 0.15
        //   30..35 s (Track 3, 05..10 s): 0.55
        //   35..40 s (Track 3, 10..15 s): 0.85
        //   40..45 s (Track 3, 15..20 s): 0.25
        var folder = _workspace.CreateFolder("flac-cue-reseek");
        var sourceWav = Path.Combine(folder, "source.wav");
        var flacFile = Path.Combine(folder, "album.flac");
        CreateSegmentedSineWav(sourceWav, sampleRate: 44100, [
            (15.0, 330.0, 0.08f),
            (10.0, 440.0, 0.35f),
            (5.0, 550.0, 0.15f),
            (5.0, 660.0, 0.55f),
            (5.0, 770.0, 0.85f),
            (5.0, 880.0, 0.25f),
        ]);

        var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = flacPath,
            Arguments = $"-f -s \"{sourceWav}\" -o \"{flacFile}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        Assert.NotNull(process);
        await process!.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        File.Delete(sourceWav);

        var cue = Path.Combine(folder, "album.cue");
        await File.WriteAllTextAsync(cue, """
            PERFORMER "Demo Artist"
            TITLE "Demo FLAC CUE Reseek Album"
            FILE "album.flac" WAVE
              TRACK 01 AUDIO
                TITLE "Demo Track 01"
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "Demo Track 02"
                INDEX 01 00:15:00
              TRACK 03 AUDIO
                TITLE "Demo Track 03"
                INDEX 01 00:25:00
            """);

        var registry = new CueSheetRegistry(new FileLogger(CreatePaths()));
        var track3Path = MediaPath.ComposeCuePath(cue, 3);
        using var reader = AudioReaderFactory.Create(track3Path, registry);

        var buffer = new float[8820]; // 0.1 s stereo @ 44.1 kHz
        float MeasurePeakAfterSeek(double? seekSeconds)
        {
            if (seekSeconds.HasValue)
            {
                reader.CurrentTime = TimeSpan.FromSeconds(seekSeconds.Value);
            }

            var read = reader.Read(buffer, 0, buffer.Length);
            Assert.True(read > 0, $"Expected samples after seek={seekSeconds?.ToString("F2") ?? "initial"}.");
            var peak = 0f;
            for (var i = 0; i < read; i++)
            {
                var abs = Math.Abs(buffer[i]);
                if (abs > peak)
                {
                    peak = abs;
                }
            }

            return peak;
        }

        // Initial read at Track 3 start (00..05 s -> 0.15)
        Assert.InRange(MeasurePeakAfterSeek(null), 0.10f, 0.22f);

        // Repeated forward, backward, cross-seektable, and seek-to-zero jumps
        (double TargetSeconds, float MinPeak, float MaxPeak)[] plan =
        [
            (6.5, 0.45f, 0.65f),
            (12.2, 0.72f, 0.95f),
            (17.1, 0.18f, 0.34f),
            (1.5, 0.10f, 0.22f),
            (11.0, 0.72f, 0.95f),
            (0.0, 0.10f, 0.22f),
            (7.8, 0.45f, 0.65f),
            (16.4, 0.18f, 0.34f),
            (13.5, 0.72f, 0.95f),
            (0.0, 0.10f, 0.22f),
        ];

        foreach (var (target, minPeak, maxPeak) in plan)
        {
            var peak = MeasurePeakAfterSeek(target);
            Assert.InRange(peak, minPeak, maxPeak);
        }
    }

    private static float ReadInitialPeak(string storagePath, CueSheetRegistry registry)
    {
        using var reader = AudioReaderFactory.Create(storagePath, registry);
        var buffer = new float[8820]; // ~0.1 s stereo @ 44.1 kHz
        var read = reader.Read(buffer, 0, buffer.Length);
        Assert.True(read > 0);
        var peak = 0f;
        for (var i = 0; i < read; i++)
        {
            var abs = Math.Abs(buffer[i]);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        return peak;
    }

    private static void CreateSegmentedSineWav(
        string path,
        int sampleRate,
        IReadOnlyList<(double Seconds, double FrequencyHz, float Amplitude)> segments)
    {
        var waveFormat = new NAudio.Wave.WaveFormat(sampleRate, 16, 2);
        using var writer = new NAudio.Wave.WaveFileWriter(path, waveFormat);
        var chunk = new float[sampleRate * 2];
        var phase = 0.0;
        foreach (var (seconds, frequency, amplitude) in segments)
        {
            var remainingFrames = (int)Math.Round(seconds * sampleRate);
            var step = 2.0 * Math.PI * frequency / sampleRate;
            while (remainingFrames > 0)
            {
                var frames = Math.Min(remainingFrames, sampleRate);
                for (var f = 0; f < frames; f++)
                {
                    var sample = (float)(Math.Sin(phase) * amplitude);
                    chunk[f * 2] = sample;
                    chunk[f * 2 + 1] = sample;
                    phase += step;
                }

                writer.WriteSamples(chunk, 0, frames * 2);
                remainingFrames -= frames;
            }
        }
    }

    [Fact]
    public void CueRegistry_MissingDeclaredWav_FallsBackToSameStemLosslessPreferringApeOverMp3()
    {
        var paths = CreatePaths();
        using var logger = new FileLogger(paths);
        var registry = new CueSheetRegistry(logger);

        var albumDir = _workspace.CreateFolder("CueFallbackPriority");
        var apePath = Path.Combine(albumDir, "Demo Album A.ape");
        var mp3Path = Path.Combine(albumDir, "Demo Album A.mp3");
        TestAudio.CreateApe(apePath, totalFrames: 3, blocksPerFrame: 73728, sampleRate: 44100);
        // 放一个同主干低优先级文件，验证无损扩展名（.ape）优先于有损扩展名（.mp3）。
        File.WriteAllBytes(mp3Path, [0x00, 0x01, 0x02]);

        var cuePath = Path.Combine(albumDir, "Demo Album A.cue");
        File.WriteAllText(cuePath, """
            PERFORMER "Demo Artist"
            TITLE "Demo Album A"
            FILE "Demo Album A.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Demo Track 01"
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "Demo Track 02"
                INDEX 01 00:02:00
            """);

        var resolved = registry.LoadTracks(cuePath);
        Assert.Equal(2, resolved.Count);
        Assert.All(resolved, track =>
            Assert.Equal(PathUtil.NormalizeFilePath(apePath), track.AudioPath, StringComparer.OrdinalIgnoreCase));

        Assert.True(registry.TryResolve(MediaPath.ComposeCuePath(cuePath, 2), out var track2));
        Assert.NotNull(track2);
        Assert.Equal(PathUtil.NormalizeFilePath(apePath), track2!.AudioPath, StringComparer.OrdinalIgnoreCase);

        // 若同目录中精确声明的 .wav 恢复存在，必须优先命中精确声明而非回退文件。
        var wavPath = Path.Combine(albumDir, "Demo Album A.wav");
        TestAudio.CreateWav(wavPath, seconds: 4);
        Assert.True(registry.TryResolve(MediaPath.ComposeCuePath(cuePath, 1), out var exactTrack1));
        Assert.Equal(PathUtil.NormalizeFilePath(wavPath), exactTrack1!.AudioPath, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Scanner_AndWatcherLookup_DeduplicateFallbackFlacAndPlayFallbackSegment()
    {
        var flacExe = TestTools.ResolveTool("flac.exe");
        if (flacExe is null)
        {
            Assert.Skip("tools\\flac.exe is not available.");
        }

        var (library, scanner, cueSheets, folderPath) = CreateLibrary();
        var folder = await library.AddFolderAsync(folderPath);
        var albumDir = Directory.CreateDirectory(Path.Combine(folderPath, "Demo Album Fallback")).FullName;
        var tempWav = Path.Combine(albumDir, "_temp_source.wav");
        var flacPath = Path.Combine(albumDir, "Demo Disc.flac");
        CreateSegmentedSineWav(tempWav, sampleRate: 44100, [(2.0, 440.0, 0.30f), (2.0, 880.0, 0.30f)]);
        using (var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = flacExe,
            Arguments = $"-f -s \"{tempWav}\" -o \"{flacPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        }))
        {
            Assert.NotNull(process);
            await process!.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }

        File.Delete(tempWav);

        var cuePath = Path.Combine(albumDir, "Demo Album Fallback.cue");
        File.WriteAllText(cuePath, """
            PERFORMER "Demo Artist"
            TITLE "Demo Album A"
            FILE "Demo Disc.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Demo Track 01"
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "Demo Track 02"
                INDEX 01 00:02:00
            """);

        // 1. 首次扫描：CUE 回退命中 Demo Disc.flac，且不把 Demo Disc.flac 重复索引为独立音轨。
        var firstScan = await scanner.ScanFolderAsync(folder);
        Assert.Equal(2, firstScan.Added);
        var tracks = await library.GetLibraryTracksAsync(folder.Id);
        Assert.Equal(2, tracks.Count);
        Assert.All(tracks, t => Assert.True(MediaPath.IsCuePath(t.Path)));
        Assert.All(tracks, t => Assert.Equal("FLAC", t.Codec));

        // 2. 二次无变更扫描走未探测快路径，同样不得重复建行或把回退 FLAC 漏成独立音轨。
        var secondScan = await scanner.ScanFolderAsync(folder);
        Assert.Equal(0, secondScan.Added);
        Assert.Equal(0, secondScan.Removed);
        Assert.Equal(2, (await library.GetLibraryTracksAsync(folder.Id)).Count);

        // 3. 分轨解码器经 AudioReaderFactory 正常播放回退 FLAC 的第 2 轨。
        Assert.InRange(ReadInitialPeak(MediaPath.ComposeCuePath(cuePath, 2), cueSheets), 0.22f, 0.38f);

        // 4. FindCueSheetsForAudio 在回退 FLAC 存在及被删除后均能识别其归属该 CUE（供监听重扫标 missing）。
        Assert.Contains(PathUtil.NormalizeFilePath(cuePath), cueSheets.FindCueSheetsForAudio(flacPath), StringComparer.OrdinalIgnoreCase);
        File.Delete(flacPath);
        Assert.Contains(PathUtil.NormalizeFilePath(cuePath), cueSheets.FindCueSheetsForAudio(flacPath), StringComparer.OrdinalIgnoreCase);

        var afterDeleteScan = await scanner.ScanFolderAsync(folder);
        Assert.Equal(2, afterDeleteScan.Removed);
        Assert.Empty(await library.GetLibraryTracksAsync(folder.Id));
    }

    private (SqliteLibraryRepository Library, LibraryScanner Scanner, CueSheetRegistry CueSheets, string FolderPath)
        CreateLibrary()
    {
        var paths = CreatePaths();
        paths.EnsureCreated();
        var logger = new FileLogger(paths);
        var database = new SqliteDatabase(paths, logger);
        var library = new SqliteLibraryRepository(database, logger);
        library.InitializeAsync().GetAwaiter().GetResult();
        var cueSheets = new CueSheetRegistry(logger);
        var scanner = new LibraryScanner(library, new TagLibTagService(logger), logger, cueSheets);
        return (library, scanner, cueSheets, _workspace.CreateFolder("Library"));
    }

    private AppPaths CreatePaths()
    {
        var paths = new AppPaths(_workspace.Combine("state"));
        paths.EnsureCreated();
        return paths;
    }
}





