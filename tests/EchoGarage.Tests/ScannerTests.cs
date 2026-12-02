using System.Collections.Concurrent;
using EchoGarage.Core.Models;
using EchoGarage.Infrastructure.Configuration;
using EchoGarage.Infrastructure.Data;
using EchoGarage.Infrastructure.Library;
using EchoGarage.Infrastructure.Logging;
using EchoGarage.Infrastructure.Tagging;

namespace EchoGarage.Tests;

public sealed class ScannerTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly SqliteLibraryRepository _library;
    private readonly SqliteDatabase _database;
    private readonly LibraryScanner _scanner;

    public ScannerTests()
    {
        var paths = new AppPaths(_workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new FileLogger(paths);
        _database = new SqliteDatabase(paths, logger);
        _library = new SqliteLibraryRepository(_database, logger);
        _library.InitializeAsync().GetAwaiter().GetResult();
        _scanner = new LibraryScanner(_library, new TagLibTagService(logger), logger);
    }

    [Fact]
    public async Task Scan_IndexesAudioFiles_AndSkipsNonAudio()
    {
        var folderPath = _workspace.CreateFolder("Album");
        TestAudio.CreateWav(Path.Combine(folderPath, "01.wav"), seconds: 1);
        TestAudio.CreateWav(Path.Combine(folderPath, "02.wav"), seconds: 2);
        File.WriteAllText(Path.Combine(folderPath, "cover.txt"), "not audio");
        Directory.CreateDirectory(Path.Combine(folderPath, "Sub"));
        TestAudio.CreateWav(Path.Combine(folderPath, "Sub", "03.wav"), seconds: 1);

        var folder = await _library.AddFolderAsync(folderPath);
        var result = await _scanner.ScanFolderAsync(folder);

        Assert.Equal(3, result.Added);
        Assert.Equal(0, result.Removed);
        Assert.Equal(0, result.Failed);
        Assert.Equal(3, await _library.GetLibraryTrackCountAsync());

        var tracks = await _library.GetLibraryTracksAsync();
        Assert.All(tracks, t => Assert.Equal("WAV", t.Codec));
        Assert.All(tracks, t => Assert.True(t.DurationMs > 500));
        Assert.All(tracks, t => Assert.NotNull(t.CoverKey));
    }

    [Fact]
    public async Task Rescan_SkipsUnchangedFiles_AndReindexesModifiedOnes()
    {
        var folderPath = _workspace.CreateFolder("Album");
        var file = TestAudio.CreateWav(Path.Combine(folderPath, "01.wav"), seconds: 1);
        var folder = await _library.AddFolderAsync(folderPath);

        var first = await _scanner.ScanFolderAsync(folder);
        Assert.Equal(1, first.Added);

        var second = await _scanner.ScanFolderAsync(folder);
        Assert.Equal(0, second.Added);
        Assert.Equal(1, second.Skipped);

        TestAudio.CreateWav(file, seconds: 3);
        TestAudio.Touch(file);

        var third = await _scanner.ScanFolderAsync(folder);
        Assert.Equal(1, third.Added);
        Assert.Equal(0, third.Skipped);

        var track = await _library.GetTrackByPathAsync(file);
        Assert.NotNull(track);
        Assert.InRange(track!.DurationMs, 2500, 3500);
    }

    [Fact]
    public async Task Rescan_MarksDeletedFilesMissing()
    {
        var folderPath = _workspace.CreateFolder("Album");
        var keep = TestAudio.CreateWav(Path.Combine(folderPath, "keep.wav"));
        var remove = TestAudio.CreateWav(Path.Combine(folderPath, "remove.wav"));
        var folder = await _library.AddFolderAsync(folderPath);
        await _scanner.ScanFolderAsync(folder);

        File.Delete(remove);
        var result = await _scanner.ScanFolderAsync(folder);

        Assert.Equal(1, result.Removed);
        var remaining = await _library.GetLibraryTracksAsync();
        Assert.Single(remaining);
        Assert.Equal(keep, remaining[0].Path);
    }

    [Fact]
    public async Task Scan_MissingFolder_DoesNotMarkEverythingMissing()
    {
        var folderPath = _workspace.CreateFolder("Album");
        TestAudio.CreateWav(Path.Combine(folderPath, "keep.wav"));
        var folder = await _library.AddFolderAsync(folderPath);
        await _scanner.ScanFolderAsync(folder);

        Directory.Delete(folderPath, recursive: true);

        var result = await _scanner.ScanFolderAsync(folder);

        Assert.Equal(0, result.Added);
        Assert.Equal(0, result.Removed);
        Assert.Single(await _library.GetLibraryTracksAsync());
    }

    [Fact]
    public async Task IndexFile_ExternalTrack_IsNotPartOfLibrary()
    {
        var path = TestAudio.CreateWav(_workspace.Combine("outside", "external.wav"));

        var track = await _scanner.IndexFileAsync(path, inLibrary: false);

        Assert.NotNull(track);
        Assert.False(track!.IsInLibrary);
        Assert.Null(track.FolderId);
        Assert.Equal(0, await _library.GetLibraryTrackCountAsync());
    }

    [Fact]
    public async Task Rescan_RepairsCachedRowsWithoutDuration()
    {
        var folderPath = _workspace.CreateFolder("Album");
        var file = TestAudio.CreateWav(Path.Combine(folderPath, "broken.wav"), seconds: 2);
        var folder = await _library.AddFolderAsync(folderPath);
        await _scanner.ScanFolderAsync(folder);
        Assert.Equal(0, await _library.GetIncompleteTrackCountAsync());

        // Simulate a row cached by an older build whose tag reader failed: the file is
        // unchanged but the metadata is unusable.
        await using (var connection = await _database.OpenConnectionAsync())
        {
            await Dapper.SqlMapper.ExecuteAsync(connection,
                "UPDATE tracks SET Title = 'stale', Artist = '', Album = '', DurationMs = 0;");
        }

        Assert.Equal(1, await _library.GetIncompleteTrackCountAsync());

        var result = await _scanner.ScanFolderAsync(folder);

        Assert.Equal(1, result.Added);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(0, await _library.GetIncompleteTrackCountAsync());
        var repaired = await _library.GetTrackByPathAsync(file);
        Assert.NotNull(repaired);
        Assert.InRange(repaired!.DurationMs, 1500, 2500);
    }

    [Fact]
    public async Task Progress_IsReported()
    {
        var folderPath = _workspace.CreateFolder("Album");
        for (var i = 0; i < 5; i++)
        {
            TestAudio.CreateWav(Path.Combine(folderPath, $"{i}.wav"));
        }

        var folder = await _library.AddFolderAsync(folderPath);
        var reports = new ConcurrentQueue<ScanProgress>();
        var progress = new Progress<ScanProgress>(reports.Enqueue);

        await _scanner.ScanFolderAsync(folder, progress);

        // Progress<T> 是异步投递的：排除并行测试争抢线程池时，扫描返回后最后一条
        // 进度回调可能尚未执行。这里等待回调落地，避免断言与回调互相竞争。
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!reports.Any(r => r.Percent is > 0 and <= 100) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.NotEmpty(reports);
        Assert.Contains(reports, r => r.Percent is > 0 and <= 100);
    }

    [Fact]
    public async Task Scan_WhenEnumerationThrows_PreservesExistingTracksAndSkipsTimestampUpdate()
    {
        var folderPath = _workspace.CreateFolder("Album");
        TestAudio.CreateWav(Path.Combine(folderPath, "01.wav"));
        TestAudio.CreateWav(Path.Combine(folderPath, "02.wav"));
        var folder = await _library.AddFolderAsync(folderPath);
        await _scanner.ScanFolderAsync(folder);

        var initialScanTime = (await _library.GetFoldersAsync()).Single(f => f.Id == folder.Id).LastScanAtUtc;
        Assert.NotNull(initialScanTime);

        var paths = new AppPaths(_workspace.Combine("state"));
        var logger = new FileLogger(paths);
        var failingScanner = new LibraryScanner(
            _library,
            new TagLibTagService(logger),
            logger,
            _ => throw new IOException("Simulated enumeration failure"));

        var result = await failingScanner.ScanFolderAsync(folder);

        Assert.Equal(0, result.Added);
        Assert.Equal(0, result.Removed);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(0, result.Failed);
        Assert.Equal(2, await _library.GetLibraryTrackCountAsync());

        var states = await _library.GetTrackStatesAsync(folder.Id);
        Assert.Equal(2, states.Count);
        Assert.All(states, s => Assert.False(s.IsMissing));

        var afterScanTime = (await _library.GetFoldersAsync()).Single(f => f.Id == folder.Id).LastScanAtUtc;
        Assert.Equal(initialScanTime, afterScanTime);
    }

    public void Dispose() => _workspace.Dispose();
}
