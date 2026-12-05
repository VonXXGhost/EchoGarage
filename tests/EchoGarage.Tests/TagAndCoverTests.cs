using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Caching;
using EchoGarage.Infrastructure.Configuration;
using EchoGarage.Infrastructure.Logging;
using EchoGarage.Infrastructure.Tagging;

namespace EchoGarage.Tests;

public sealed class TagAndCoverTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly TagLibTagService _tags;

    public TagAndCoverTests()
    {
        var paths = new AppPaths(_workspace.Combine("state"));
        paths.EnsureCreated();
        _tags = new TagLibTagService(new FileLogger(paths));
    }

    [Fact]
    public void WriteThenRead_RoundTripsAllEditableFields()
    {
        var path = TestAudio.CreateWav(_workspace.Combine("media", "tagged.wav"));
        var edit = new TagEditModel
        {
            Title = "标题 A",
            Artist = "艺术家 A",
            Album = "专辑 A",
            AlbumArtist = "专辑艺术家 A",
            Composer = "作曲家 A",
            Genre = "电子",
            Comment = "备注",
            Year = 2024,
            TrackNumber = 7,
            DiscNumber = 2,
            NewCoverBytes = TestAudio.CoverBytes(),
            NewCoverMime = "image/png"
        };

        _tags.Write(path, edit);
        var stored = _tags.Read(path);

        Assert.Equal("标题 A", stored.Title);
        Assert.Equal("艺术家 A", stored.Artist);
        Assert.Equal("专辑 A", stored.Album);
        Assert.Equal("专辑艺术家 A", stored.AlbumArtist);
        Assert.Equal("作曲家 A", stored.Composer);
        Assert.Equal("电子", stored.Genre);
        Assert.Equal("备注", stored.Comment);
        Assert.Equal(2024, stored.Year);
        Assert.Equal(7, stored.TrackNumber);
        Assert.Equal(2, stored.DiscNumber);
        Assert.NotNull(stored.CoverBytes);
        Assert.Equal("WAV", stored.Codec);
    }

    [Fact]
    public void ReadWithoutCover_StillReturnsTagsAndDuration()
    {
        var path = TestAudio.CreateWav(_workspace.Combine("media", "scan.wav"), seconds: 2);
        _tags.Write(path, new TagEditModel
        {
            Title = "扫描标题",
            Artist = "扫描艺术家",
            Album = "扫描专辑"
        });

        var tag = _tags.Read(path, includeCover: false);

        Assert.Equal("扫描标题", tag.Title);
        Assert.Equal("扫描艺术家", tag.Artist);
        Assert.Equal("扫描专辑", tag.Album);
        Assert.InRange(tag.DurationMs, 1800, 2200);
        Assert.Null(tag.CoverBytes);
    }

    [Fact]
    public void Write_CanReplaceAndRemoveCover()
    {
        var path = TestAudio.CreateWav(_workspace.Combine("media", "cover.wav"));
        _tags.Write(path, new TagEditModel { Title = "t", NewCoverBytes = TestAudio.CoverBytes(), NewCoverMime = "image/png" });
        Assert.NotNull(_tags.Read(path).CoverBytes);

        _tags.Write(path, new TagEditModel { Title = "t", RemoveCover = true });
        Assert.Null(_tags.Read(path).CoverBytes);
    }

    [Fact]
    public void EditingTwice_PreservesFilePlayability()
    {
        var path = TestAudio.CreateWav(_workspace.Combine("media", "twice.wav"), seconds: 1);
        _tags.Write(path, new TagEditModel { Title = "one" });
        _tags.Write(path, new TagEditModel { Title = "two", Artist = "artist" });

        var stored = _tags.Read(path);
        Assert.Equal("two", stored.Title);
        Assert.InRange(stored.DurationMs, 800, 1200);
    }

    [Fact]
    public void WriteThenRead_RoundTripsDetailedYearText()
    {
        // ID3v2 的 TDRC 支持 "2023-05-12" 这类详细日期，读取时应保留原始文本（Year 仍是 2023）。
        var path = TestAudio.CreateWav(_workspace.Combine("media", "detailed-year.wav"));
        _tags.Write(path, new TagEditModel
        {
            Title = "标题",
            Year = 2023,
            YearText = "2023-05-12"
        });

        var stored = _tags.Read(path);

        Assert.Equal(2023, stored.Year);
        Assert.Equal("2023-05-12", stored.YearText);
    }

    [Fact]
    public void EditingOtherFields_KeepsDetailedYearText()
    {
        // 回归：只改标题时不能把详细日期覆盖成纯年份。
        var path = TestAudio.CreateWav(_workspace.Combine("media", "keep-detailed-year.wav"));
        _tags.Write(path, new TagEditModel { Title = "one", Year = 2023, YearText = "2023-05-12" });

        // 模拟属性面板：只提交标题，年份字段没有出现在编辑里（YearChanged=false）。
        _tags.Write(path, new TagEditModel { Title = "two", Year = 2023, YearChanged = false });

        var stored = _tags.Read(path);

        Assert.Equal("two", stored.Title);
        Assert.Equal(2023, stored.Year);
        Assert.Equal("2023-05-12", stored.YearText);
    }

    [Fact]
    public void ClearingYear_RemovesDetailedYearText()
    {
        var path = TestAudio.CreateWav(_workspace.Combine("media", "clear-detailed-year.wav"));
        _tags.Write(path, new TagEditModel { Title = "x", Year = 2023, YearText = "2023-05-12" });

        _tags.Write(path, new TagEditModel { Title = "x", Year = 0, YearText = null, YearChanged = true });

        var stored = _tags.Read(path);

        Assert.Null(stored.Year);
        Assert.Null(stored.YearText);
    }

    [Fact]
    public void WriteThenRead_PlainYearFallsBackToYearText()
    {
        var path = TestAudio.CreateWav(_workspace.Combine("media", "plain-year.wav"));
        _tags.Write(path, new TagEditModel { Title = "x", Year = 2024 });

        var stored = _tags.Read(path);

        Assert.Equal(2024, stored.Year);
        Assert.Equal("2024", stored.YearText);
    }

    [Fact]
    public async Task CoverCache_ExtractsCoverToDisk_AndCachesNegativeResults()
    {
        var paths = new AppPaths(_workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new FileLogger(paths);
        var cache = new FileCoverCache(paths.DefaultCacheDirectory, logger);

        var withCover = TestAudio.CreateWav(_workspace.Combine("media", "with.wav"));
        _tags.Write(withCover, new TagEditModel { Title = "x", NewCoverBytes = TestAudio.CoverBytes(), NewCoverMime = "image/png" });
        var info = new FileInfo(withCover);

        var key = CoverKeyFactory.ForTrack(withCover, "album", "artist");
        var resolved = await cache.EnsureAsync(new CoverRequest(withCover, key, info.LastWriteTimeUtc, info.Length));

        Assert.NotNull(resolved);
        Assert.True(File.Exists(resolved));
        Assert.Equal(resolved, cache.Resolve(key));

        var withoutCover = TestAudio.CreateWav(_workspace.Combine("media", "without.wav"));
        var info2 = new FileInfo(withoutCover);
        var key2 = CoverKeyFactory.ForTrack(withoutCover, "album2", "artist");
        var missing = await cache.EnsureAsync(new CoverRequest(withoutCover, key2, info2.LastWriteTimeUtc, info2.Length));

        Assert.Null(missing);
        Assert.True(File.Exists(Path.Combine(cache.CoversDirectory, key2 + ".none")));
    }

    [Fact]
    public async Task CoverCache_ResolveIgnoresZeroLengthFile_AndReextracts()
    {
        var paths = new AppPaths(_workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new FileLogger(paths);
        var cache = new FileCoverCache(paths.DefaultCacheDirectory, logger);

        var track = TestAudio.CreateWav(_workspace.Combine("media", "zero-length.wav"));
        _tags.Write(track, new TagEditModel { Title = "x", NewCoverBytes = TestAudio.CoverBytes(), NewCoverMime = "image/png" });
        var info = new FileInfo(track);
        var key = CoverKeyFactory.ForTrack(track, "album", "artist");

        // An interrupted write can leave a zero-length image file behind; it must be treated as
        // missing so the artwork gets extracted again instead of being decoded forever.
        await File.WriteAllBytesAsync(Path.Combine(cache.CoversDirectory, key + ".png"), []);
        Assert.Null(cache.Resolve(key));

        var resolved = await cache.EnsureAsync(new CoverRequest(track, key, info.LastWriteTimeUtc, info.Length));
        Assert.NotNull(resolved);
        Assert.True(new FileInfo(resolved!).Length > 0);
    }

    [Fact]
    public async Task CoverCache_WritesAtomicallyAndLeavesNoTempFiles()
    {
        var paths = new AppPaths(_workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new FileLogger(paths);
        var cache = new FileCoverCache(paths.DefaultCacheDirectory, logger);

        var track = TestAudio.CreateWav(_workspace.Combine("media", "atomic.wav"));
        _tags.Write(track, new TagEditModel { Title = "x", NewCoverBytes = TestAudio.CoverBytes(), NewCoverMime = "image/png" });
        var info = new FileInfo(track);
        var key = CoverKeyFactory.ForTrack(track, "album", "artist");

        var resolved = await cache.EnsureAsync(new CoverRequest(track, key, info.LastWriteTimeUtc, info.Length));

        Assert.NotNull(resolved);
        Assert.True(new FileInfo(resolved!).Length > 0);
        Assert.Empty(Directory.GetFiles(cache.CoversDirectory, "*.tmp*"));
    }

    [Fact]
    public async Task CoverCache_InvalidatesWhenSourceFileChanges()
    {
        var paths = new AppPaths(_workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new FileLogger(paths);
        var cache = new FileCoverCache(paths.DefaultCacheDirectory, logger);

        var track = TestAudio.CreateWav(_workspace.Combine("media", "changing.wav"));
        _tags.Write(track, new TagEditModel { Title = "a", NewCoverBytes = TestAudio.CoverBytes(), NewCoverMime = "image/png" });
        // Empty album => per-file cache key, which is stamped by that file's own mtime/size.
        var key = CoverKeyFactory.ForTrack(track, string.Empty, "artist");
        var info = new FileInfo(track);
        var first = await cache.EnsureAsync(new CoverRequest(track, key, info.LastWriteTimeUtc, info.Length));
        Assert.NotNull(first);

        // Removing the embedded cover must invalidate the previously cached image.
        _tags.Write(track, new TagEditModel { Title = "b", RemoveCover = true });
        var info2 = new FileInfo(track);
        var second = await cache.EnsureAsync(new CoverRequest(track, key, info2.LastWriteTimeUtc, info2.Length));

        Assert.Null(second);
        Assert.Null(cache.Resolve(key));
        Assert.True(File.Exists(Path.Combine(cache.CoversDirectory, key + ".none")));
    }

    [Fact]
    public async Task CoverCache_InvalidateRemovesAlbumCover()
    {
        var paths = new AppPaths(_workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new FileLogger(paths);
        var cache = new FileCoverCache(paths.DefaultCacheDirectory, logger);

        var track = TestAudio.CreateWav(_workspace.Combine("media", "invalidate.wav"));
        _tags.Write(track, new TagEditModel { Title = "x", NewCoverBytes = TestAudio.CoverBytes(), NewCoverMime = "image/png" });
        var info = new FileInfo(track);
        var key = CoverKeyFactory.ForTrack(track, "album", "artist");
        Assert.NotNull(await cache.EnsureAsync(new CoverRequest(track, key, info.LastWriteTimeUtc, info.Length)));

        cache.Invalidate(key);

        Assert.Null(cache.Resolve(key));
        Assert.False(File.Exists(Path.Combine(cache.CoversDirectory, key + ".stamp")));
    }

    [Fact]
    public async Task CoverCache_AlbumKey_KeepsReplacedFolderCoverUntilExplicitInvalidate()
    {
        var paths = new AppPaths(_workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new FileLogger(paths);
        var cache = new FileCoverCache(paths.DefaultCacheDirectory, logger);

        var folder = _workspace.CreateFolder("folder-cover");
        var track = TestAudio.CreateWav(Path.Combine(folder, "song.wav"));
        // No embedded artwork: the folder cover is the only source, and the album key is shared
        // by every track of the album, so it ignores the individual track's mtime/size stamp.
        var coverPath = Path.Combine(folder, "cover.png");
        byte[] oldArtwork = [1, 2, 3, 4];
        byte[] newArtwork = [9, 8, 7, 6, 5];
        await File.WriteAllBytesAsync(coverPath, oldArtwork);

        var info = new FileInfo(track);
        var key = CoverKeyFactory.ForTrack(track, "album", "artist");
        var resolved = await cache.EnsureAsync(new CoverRequest(track, key, info.LastWriteTimeUtc, info.Length));
        Assert.NotNull(resolved);
        Assert.Equal(oldArtwork, await File.ReadAllBytesAsync(resolved!));

        // Simulates replacing cover.jpg outside the app while the track file is untouched.
        await File.WriteAllBytesAsync(coverPath, newArtwork);
        var beforeRefresh = await cache.EnsureAsync(new CoverRequest(track, key, info.LastWriteTimeUtc, info.Length));
        Assert.Equal(oldArtwork, await File.ReadAllBytesAsync(beforeRefresh!));

        cache.Invalidate(key);
        var afterRefresh = await cache.EnsureAsync(new CoverRequest(track, key, info.LastWriteTimeUtc, info.Length));
        Assert.NotNull(afterRefresh);
        Assert.Equal(newArtwork, await File.ReadAllBytesAsync(afterRefresh!));
    }

    [Fact]
    public async Task CoverCache_AlbumKey_SurvivesDifferentTrackStamps()
    {
        var paths = new AppPaths(_workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new FileLogger(paths);
        var cache = new FileCoverCache(paths.DefaultCacheDirectory, logger);

        var folder = _workspace.Combine("media", "album");
        var first = TestAudio.CreateWav(Path.Combine(folder, "01.wav"));
        var second = TestAudio.CreateWav(Path.Combine(folder, "02.wav"));
        _tags.Write(second, new TagEditModel { Title = "x", NewCoverBytes = TestAudio.CoverBytes(), NewCoverMime = "image/png" });

        var key = CoverKeyFactory.ForTrack(first, "Same Album", "Same Artist");
        Assert.Equal(key, CoverKeyFactory.ForTrack(second, "Same Album", "Same Artist"));

        var firstInfo = new FileInfo(first);
        var secondInfo = new FileInfo(second);

        // First track has no cover: a negative marker is cached.
        Assert.Null(await cache.EnsureAsync(new CoverRequest(first, key, firstInfo.LastWriteTimeUtc, firstInfo.Length)));

        // Second track of the same album has the cover: it must replace the negative marker.
        var image = await cache.EnsureAsync(new CoverRequest(second, key, secondInfo.LastWriteTimeUtc, secondInfo.Length));
        Assert.NotNull(image);

        // Asking again with the first track's stamp must not delete the shared album cover.
        var again = await cache.EnsureAsync(new CoverRequest(first, key, firstInfo.LastWriteTimeUtc, firstInfo.Length));
        Assert.NotNull(again);
        Assert.True(File.Exists(image));
    }

    [Fact]
    public async Task CoverCache_RelocateMovesFiles()
    {
        var paths = new AppPaths(_workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new FileLogger(paths);
        var cache = new FileCoverCache(_workspace.Combine("cache-a"), logger);
        var track = TestAudio.CreateWav(_workspace.Combine("media", "relocate.wav"));
        _tags.Write(track, new TagEditModel { Title = "x", NewCoverBytes = TestAudio.CoverBytes(), NewCoverMime = "image/png" });
        var info = new FileInfo(track);
        var key = CoverKeyFactory.ForTrack(track, "album", "artist");
        await cache.EnsureAsync(new CoverRequest(track, key, info.LastWriteTimeUtc, info.Length));

        await cache.RelocateAsync(_workspace.Combine("cache-b"));

        Assert.NotNull(cache.Resolve(key));
        Assert.StartsWith(_workspace.Combine("cache-b"), cache.CoversDirectory, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BatchEdit_WritesOnlyModifiedFieldsAndKeepsPerFileValues()
    {
        var first = TestAudio.CreateWav(_workspace.Combine("media", "batch-a.wav"));
        var second = TestAudio.CreateWav(_workspace.Combine("media", "batch-b.wav"));
        _tags.Write(first, new TagEditModel { Title = "A 标题", Artist = "艺术家 A", Album = "专辑 A" });
        _tags.Write(second, new TagEditModel { Title = "B 标题", Artist = "艺术家 B", Album = "专辑 B" });

        var edit = new TagBatchEdit();
        edit.Fields[TagFieldKeys.Album] = "统一专辑";
        edit.Fields[TagFieldKeys.Comment] = "批量备注";
        _tags.Write(first, TagBatchEditor.CreateEdit(_tags.Read(first), edit));
        _tags.Write(second, TagBatchEditor.CreateEdit(_tags.Read(second), edit));

        var readFirst = _tags.Read(first);
        var readSecond = _tags.Read(second);
        Assert.Equal("统一专辑", readFirst.Album);
        Assert.Equal("统一专辑", readSecond.Album);
        Assert.Equal("批量备注", readFirst.Comment);
        Assert.Equal("批量备注", readSecond.Comment);
        Assert.Equal("A 标题", readFirst.Title);
        Assert.Equal("B 标题", readSecond.Title);
        Assert.Equal("艺术家 A", readFirst.Artist);
        Assert.Equal("艺术家 B", readSecond.Artist);
    }

    [Fact]
    public void AdditionalTags_RoundTripEditAndRemove()
    {
        var path = TestAudio.CreateWav(_workspace.Combine("media", "extra-tags.wav"));
        var create = new TagEditModel { Title = "t" };
        create.AdditionalTagChanges.Add(new AudioTagChange(AdditionalTagKinds.Id3Text, "TIT1", "Grouping"));
        create.AdditionalTagChanges.Add(new AudioTagChange(AdditionalTagKinds.Id3UserText, "MOOD", "Happy"));
        _tags.Write(path, create);

        var stored = _tags.Read(path).AdditionalTags;
        var grouping = Assert.Single(stored, tag => tag.Kind == AdditionalTagKinds.Id3Text && tag.Key == "TIT1");
        Assert.Equal("分组", grouping.Name);
        Assert.Equal("Grouping", grouping.Value);
        var mood = Assert.Single(stored, tag => tag.Kind == AdditionalTagKinds.Id3UserText && tag.Key == "MOOD");
        Assert.Equal("MOOD", mood.Name);
        Assert.Equal("Happy", mood.Value);

        var update = new TagEditModel { Title = "t" };
        update.AdditionalTagChanges.Add(new AudioTagChange(AdditionalTagKinds.Id3Text, "TIT1", "New grouping"));
        _tags.Write(path, update);
        Assert.Contains(
            _tags.Read(path).AdditionalTags,
            tag => tag.Kind == AdditionalTagKinds.Id3Text && tag.Key == "TIT1" && tag.Value == "New grouping");

        var remove = new TagEditModel { Title = "t" };
        remove.AdditionalTagChanges.Add(new AudioTagChange(AdditionalTagKinds.Id3Text, "TIT1", null));
        remove.AdditionalTagChanges.Add(new AudioTagChange(AdditionalTagKinds.Id3UserText, "MOOD", string.Empty));
        _tags.Write(path, remove);

        var afterRemoval = _tags.Read(path).AdditionalTags;
        Assert.DoesNotContain(afterRemoval, tag => tag.Kind == AdditionalTagKinds.Id3Text && tag.Key == "TIT1");
        Assert.DoesNotContain(afterRemoval, tag => tag.Kind == AdditionalTagKinds.Id3UserText && tag.Key == "MOOD");
    }

    public void Dispose() => _workspace.Dispose();
}
