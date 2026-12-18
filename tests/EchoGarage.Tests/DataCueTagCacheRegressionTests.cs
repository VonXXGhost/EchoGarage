using System.Globalization;
using System.Text;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Caching;
using EchoGarage.Infrastructure.Configuration;
using EchoGarage.Infrastructure.Cue;
using EchoGarage.Infrastructure.Data;
using EchoGarage.Infrastructure.Files;
using EchoGarage.Infrastructure.Library;
using EchoGarage.Infrastructure.Tagging;

namespace EchoGarage.Tests;

/// <summary>
/// Data、CUE、Tagging、Caching 与 FileOperation 审计回归测试：
/// 覆盖长额外标签保留、只读标签写入保护、多标签容器优先级与别名清理、.aac 默认标签类型、
/// 非 ASCII 大小写重复行容错、FolderId 保留与 CUE 去重、冷启动未变 CUE 免探测、
/// BOM-less UTF-16 CUE、单轨 TryResolve、Upsert 保留 Rating、索引前缀范围查询、
/// 多智能播放列表单遍统计、封面与波形缓存并发/迁移、跨卷只读移动回滚及监听/候选并发。
/// </summary>
public sealed class DataCueTagCacheRegressionTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly List<string> _readOnlyPaths = [];

    public void Dispose()
    {
        foreach (var path in _readOnlyPaths)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                }
            }
            catch
            {
                // Best effort cleanup before workspace deletion.
            }
        }

        _workspace.Dispose();
    }

    // =====================================================================
    // 1. TagLibTagService: >400 chars, ReadOnly, Multi-tag & .aac
    // =====================================================================

    [Fact]
    public void TagLibTagService_AdditionalTags_PreservesFullTextBeyond400Chars()
    {
        var tags = new TagLibTagService(new RecordingLogger());
        var path = TestAudio.CreateWav(_workspace.Combine("tags", "demo-long-tags.wav"));
        var longLyrics = string.Join("\n", Enumerable.Range(1, 30).Select(i => $"Demo Lyric Line {i:00} — EchoGarage Regression Payload 0123456789"));
        var longGrouping = new string('G', 650);
        Assert.True(longLyrics.Length > 1000);

        var edit = new TagEditModel
        {
            Title = "Demo Track 01",
            Artist = "Demo Artist",
            Album = "Demo Album A"
        };
        edit.AdditionalTagChanges.Add(new AudioTagChange(AdditionalTagKinds.Id3UserText, "LYRICS", longLyrics));
        edit.AdditionalTagChanges.Add(new AudioTagChange(AdditionalTagKinds.Id3Text, "TIT1", longGrouping));
        tags.Write(path, edit);

        var stored = tags.Read(path, includeCover: false);
        var storedLyrics = Assert.Single(stored.AdditionalTags, t => t.Kind == AdditionalTagKinds.Id3UserText && t.Key == "LYRICS");
        Assert.Equal(longLyrics, storedLyrics.Value);
        Assert.DoesNotContain("…", storedLyrics.Value);

        var storedGrouping = Assert.Single(stored.AdditionalTags, t => t.Kind == AdditionalTagKinds.Id3Text && t.Key == "TIT1");
        Assert.Equal(longGrouping, storedGrouping.Value);

        // 后续通过批量编辑仅改标题时，完整额外标签不能被截断或丢失。
        var batch = new TagBatchEdit();
        batch.Fields[TagFieldKeys.Title] = "Demo Track 01 (Edited)";
        tags.Write(path, TagBatchEditor.CreateEdit(stored, batch));

        var afterEdit = tags.Read(path, includeCover: false);
        var lyricsAfterEdit = Assert.Single(afterEdit.AdditionalTags, t => t.Kind == AdditionalTagKinds.Id3UserText && t.Key == "LYRICS");
        Assert.Equal(longLyrics, lyricsAfterEdit.Value);
    }

    [Fact]
    public void TagLibTagService_ReadOnlyFile_ThrowsClearErrorAndLeavesNoTempCopies()
    {
        var tags = new TagLibTagService(new RecordingLogger());
        var folder = _workspace.CreateFolder("readonly-tag");
        var path = TestAudio.CreateWav(Path.Combine(folder, "demo-readonly.wav"));
        File.SetAttributes(path, FileAttributes.ReadOnly);
        _readOnlyPaths.Add(path);

        var ex = Assert.Throws<UnauthorizedAccessException>(() =>
            tags.Write(path, new TagEditModel { Title = "Demo Track 01" }));

        Assert.Contains("只读", ex.Message);
        Assert.Single(Directory.GetFiles(folder));
        Assert.Empty(Directory.GetFiles(folder, "*.echogarage-*"));
    }

    [Fact]
    public void TagLibTagService_MultiTagApe_PrefersNativeApeAndSyncsAliasesAndSecondaryId3v2()
    {
        var tags = new TagLibTagService(new RecordingLogger());
        var apePath = TestAudio.CreateApe(_workspace.Combine("tags", "demo-multitag.ape"));

        // 同时写入原生 APEv2 与次级 ID3v2 标签，并在 APE 中塞入旧别名 TBPM / TEMPO。
        using (var raw = TagLib.File.Create(apePath))
        {
            var id3v2 = Assert.IsType<TagLib.Id3v2.Tag>(raw.GetTag(TagLib.TagTypes.Id3v2, true));
            id3v2.Title = "Demo Track 01";
            id3v2.SetTextFrame(TagLib.ByteVector.FromString("TDRC", TagLib.StringType.Latin1), "2020-01-01");
            id3v2.SetTextFrame(TagLib.ByteVector.FromString("TBPM", TagLib.StringType.Latin1), "98");

            var ape = Assert.IsType<TagLib.Ape.Tag>(raw.GetTag(TagLib.TagTypes.Ape, true));
            ape.Title = "Demo Track 01";
            ape.SetValue("Year", "2025-06-04");
            ape.SetValue("BPM", "128.5");
            ape.SetValue("TBPM", "110");
            ape.SetValue("TEMPO", "112");
            raw.Save();
        }

        // 读取时 .ape 必须优先读原生 APE 标签，不能被次级 ID3v2 遮盖。
        var initial = tags.Read(apePath, includeCover: false);
        Assert.Equal("2025-06-04", initial.YearText);
        Assert.Equal(128.5, initial.Bpm);
        Assert.Equal(128.5, tags.ReadBpmOnly(apePath).Bpm);

        // 更新 BPM 与年份：APE 清理旧别名，且已存在的次级 ID3v2 同步更新。
        tags.Write(apePath, new TagEditModel
        {
            Title = "Demo Track 01",
            Year = 2026,
            YearText = "2026-03-15",
            YearChanged = true,
            Bpm = 132.5,
            BpmChanged = true
        });

        var updated = tags.Read(apePath, includeCover: false);
        Assert.Equal("2026-03-15", updated.YearText);
        Assert.Equal(132.5, updated.Bpm);

        using (var verify = TagLib.File.Create(apePath))
        {
            var ape = Assert.IsType<TagLib.Ape.Tag>(verify.GetTag(TagLib.TagTypes.Ape, false));
            Assert.Equal("132.5", ape.GetItem("BPM")?.ToString());
            Assert.Null(ape.GetItem("TBPM"));
            Assert.Null(ape.GetItem("TEMPO"));

            var id3v2 = Assert.IsType<TagLib.Id3v2.Tag>(verify.GetTag(TagLib.TagTypes.Id3v2, false));
            Assert.Equal("132.5", id3v2.GetTextAsString(TagLib.ByteVector.FromString("TBPM", TagLib.StringType.Latin1)));
            Assert.Equal("2026-03-15", id3v2.GetTextAsString(TagLib.ByteVector.FromString("TDRC", TagLib.StringType.Latin1)));
        }

        // 清除 BPM 与年份后，次级标签与别名都不应让旧值复活。
        tags.Write(apePath, new TagEditModel
        {
            Title = "Demo Track 01",
            Year = 0,
            YearText = null,
            YearChanged = true,
            Bpm = null,
            BpmChanged = true
        });

        var cleared = tags.Read(apePath, includeCover: false);
        Assert.Null(cleared.Bpm);
        Assert.Null(cleared.Year);
        Assert.Null(cleared.YearText);
    }

    [Fact]
    public void TagLibTagService_DefaultTagTypeFor_SupportsAacAsId3v2()
    {
        Assert.Equal(TagLib.TagTypes.Id3v2, TagLibTagService.DefaultTagTypeFor("Demo Track 01.aac"));
        Assert.Equal(TagLib.TagTypes.Xiph, TagLibTagService.DefaultTagTypeFor("Demo Track 01.flac"));
        Assert.Equal(TagLib.TagTypes.Ape, TagLibTagService.DefaultTagTypeFor("Demo Track 01.ape"));
        Assert.Equal(TagLib.TagTypes.Apple, TagLibTagService.DefaultTagTypeFor("Demo Track 01.m4a"));
    }

    // =====================================================================
    // 2. LibraryScanner: non-ASCII duplicates, FolderId, CUE dedup & cold startup
    // =====================================================================

    [Fact]
    public async Task LibraryScanner_NonAsciiCaseDuplicateRows_DoesNotCrashAndMarksStaleDuplicateMissing()
    {
        var (database, library, _, scanner, _, _) = CreateStack();
        var folderPath = _workspace.CreateFolder("non-ascii-case");
        var upperFile = TestAudio.CreateWav(Path.Combine(folderPath, "CAFÉ.wav"), seconds: 2);
        var info = new FileInfo(upperFile);
        var lowerPath = Path.Combine(folderPath, "café.wav");

        var folder = await library.AddFolderAsync(folderPath);
        await using (var conn = await database.OpenConnectionAsync())
        {
            var stamp = info.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture);
            await Dapper.SqlMapper.ExecuteAsync(conn, """
                INSERT INTO tracks (Path, FolderId, IsInLibrary, IsMissing, Title, DurationMs, FileSize, ModifiedAtUtc, AddedAtUtc, Codec)
                VALUES
                    (@lowerPath, @folderId, 1, 0, 'Demo Lower', 2000, @size, @stamp, @stamp, 'WAV'),
                    (@upperPath, @folderId, 1, 0, 'Demo Upper', 2000, @size, @stamp, @stamp, 'WAV');
                """, new { lowerPath, upperPath = upperFile, folderId = folder.Id, size = info.Length, stamp });
        }

        // 两个路径在 OrdinalIgnoreCase 下冲突，但扫描不能崩溃，且应把旧大小写重复行标为缺失。
        var result = await scanner.ScanFolderAsync(folder);

        Assert.Equal(0, result.Failed);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(1, result.Removed);

        var active = await library.GetLibraryTracksAsync(folder.Id);
        var single = Assert.Single(active);
        Assert.Equal(upperFile, single.Path);
    }

    [Fact]
    public async Task LibraryScanner_IndexFilesAsync_SetsAndPreservesFolderId_AndDeduplicatesCueAudio()
    {
        var (_, library, _, scanner, _, _) = CreateStack();
        var folderPath = _workspace.CreateFolder("lib-index");
        var folder = await library.AddFolderAsync(folderPath);

        var standalone = TestAudio.CreateWav(Path.Combine(folderPath, "demo-standalone.wav"), seconds: 1);
        var cueAudio = TestAudio.CreateWav(Path.Combine(folderPath, "disc.wav"), seconds: 4);
        var cueFile = Path.Combine(folderPath, "album.cue");
        await File.WriteAllTextAsync(cueFile, SampleCue("disc.wav"));

        var brokenAudio = TestAudio.CreateWav(Path.Combine(folderPath, "broken-disc.wav"), seconds: 1);
        await File.WriteAllTextAsync(Path.Combine(folderPath, "broken.cue"), "TITLE \"Broken\"\n");

        // 1. 显式传 folderId 入库。
        var indexedStandalone = await scanner.IndexFilesAsync([standalone], inLibrary: true, folderId: folder.Id);
        var track = Assert.Single(indexedStandalone);
        Assert.True(track.IsInLibrary);
        Assert.Equal(folder.Id, track.FolderId);

        // 2. 以 inLibrary: false, folderId: null 重建既有库内文件时，不得把原有 FolderId 抹成 NULL。
        var reindexedBatch = await scanner.IndexFilesAsync([standalone], inLibrary: false, folderId: null);
        Assert.Equal(folder.Id, Assert.Single(reindexedBatch).FolderId);
        var reindexedSingle = await scanner.IndexFileAsync(standalone, inLibrary: false, folderId: null);
        Assert.NotNull(reindexedSingle);
        Assert.Equal(folder.Id, reindexedSingle!.FolderId);
        var storedStandalone = await library.GetTrackByPathAsync(standalone);
        Assert.NotNull(storedStandalone);
        Assert.Equal(folder.Id, storedStandalone!.FolderId);
        Assert.True(storedStandalone.IsInLibrary);

        // 3. 库内被有效同级 CUE 引用的音频文件，单独传入 IndexFilesAsync(inLibrary: true) 不应生成独立重复行。
        var cueIndexed = await scanner.IndexFilesAsync([cueAudio], inLibrary: true, folderId: folder.Id);
        Assert.Equal(2, cueIndexed.Count);
        Assert.All(cueIndexed, t =>
        {
            Assert.True(MediaPath.IsCuePath(t.Path));
            Assert.Equal(folder.Id, t.FolderId);
        });
        Assert.Null(await library.GetTrackByPathAsync(cueAudio));

        // 4. 损坏的 CUE 不应阻塞同目录音频正常索引。
        var brokenIndexed = await scanner.IndexFilesAsync([brokenAudio], inLibrary: true, folderId: folder.Id);
        Assert.Equal(brokenAudio, Assert.Single(brokenIndexed).Path);

        // 5. 外部目录（inLibrary: false）单独拖入音频文件仍按单轨索引。
        var extFolder = _workspace.CreateFolder("ext-standalone");
        var extAudio = TestAudio.CreateWav(Path.Combine(extFolder, "ext-disc.wav"), seconds: 4);
        await File.WriteAllTextAsync(Path.Combine(extFolder, "ext.cue"), SampleCue("ext-disc.wav"));
        var extIndexed = await scanner.IndexFilesAsync([extAudio], inLibrary: false, folderId: null);
        var extTrack = Assert.Single(extIndexed);
        Assert.Equal(extAudio, extTrack.Path);
        Assert.False(extTrack.IsInLibrary);
        Assert.Null(extTrack.FolderId);
    }

    [Fact]
    public async Task LibraryScanner_ColdStartupUnchangedCue_SkipsProbingAudioFile_AndNoDoubleCount()
    {
        var (_, library, _, scanner, _, _) = CreateStack();
        var folderPath = _workspace.CreateFolder("cold-cue");
        var audio = TestAudio.CreateWav(Path.Combine(folderPath, "disc.wav"), seconds: 4);
        var cue = Path.Combine(folderPath, "album.cue");
        await File.WriteAllTextAsync(cue, SampleCue("disc.wav"));

        var folder = await library.AddFolderAsync(folderPath);
        var first = await scanner.ScanFolderAsync(folder);
        Assert.Equal(2, first.Added);
        Assert.Equal(0, first.Updated);

        // 模拟冷启动：全新的 CueSheetRegistry（空探测缓存），同时独占锁定音频文件；
        // 未变化的 CUE 专辑应完全跳过音频探测，不触发 TagLib/FFmpeg 读取错误。
        var coldLogger = new RecordingLogger();
        var coldRegistry = new CueSheetRegistry(coldLogger);
        var coldScanner = new LibraryScanner(library, new TagLibTagService(coldLogger), coldLogger, coldRegistry);

        using (new FileStream(audio, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var second = await coldScanner.ScanFolderAsync(folder);
            Assert.Equal(0, second.Added);
            Assert.Equal(0, second.Updated);
            Assert.Equal(2, second.Skipped);
            Assert.Equal(0, second.Failed);
        }

        Assert.DoesNotContain(coldLogger.Debugs, msg => msg.Contains("CUE audio probe", StringComparison.OrdinalIgnoreCase));
    }

    // =====================================================================
    // 3. CueSheetRegistry: BOM-less UTF-16, malformed tolerance, O(1) TryResolve
    // =====================================================================

    [Fact]
    public async Task CueSheetRegistry_DecodesBomlessUtf16_ToleratesCorruptCue_AndTryResolveReadsSingleTrackOnly()
    {
        var logger = new RecordingLogger();
        var registry = new CueSheetRegistry(logger);
        var folder = _workspace.CreateFolder("cue-reg");

        var utf16CueContent = """
            PERFORMER "Demo Artist"
            TITLE "演示专辑 A"
            FILE "disc.wav" WAVE
              TRACK 01 AUDIO
                TITLE "演示曲目 01"
                INDEX 01 00:00:00
            """;

        var lePath = Path.Combine(folder, "bomless-le.cue");
        await File.WriteAllBytesAsync(lePath, Encoding.Unicode.GetBytes(utf16CueContent));
        var leSheet = registry.TryLoad(lePath, out var leError);
        Assert.Null(leError);
        Assert.NotNull(leSheet);
        Assert.Equal("演示专辑 A", leSheet!.Title);
        Assert.Equal("演示曲目 01", leSheet.Tracks[0].Title);

        var bePath = Path.Combine(folder, "bomless-be.cue");
        await File.WriteAllBytesAsync(bePath, Encoding.BigEndianUnicode.GetBytes(utf16CueContent));
        var beSheet = registry.TryLoad(bePath, out var beError);
        Assert.Null(beError);
        Assert.NotNull(beSheet);
        Assert.Equal("演示专辑 A", beSheet!.Title);
        Assert.Equal("演示曲目 01", beSheet.Tracks[0].Title);

        // 非法路径 / 损坏 CUE 应温和返回 null 而非抛异常。
        var badPath = Path.Combine(folder, "corrupt.cue");
        await File.WriteAllTextAsync(badPath, "FILE \"bad\0name.wav\" WAVE\n  TRACK 01 AUDIO\n    INDEX 01 00:00:00\n");
        Assert.Null(registry.TryLoad(badPath, out var badError));
        Assert.NotNull(badError);
        Assert.Null(registry.TryLoad("bad\0cue.cue", out var badArgError));
        Assert.NotNull(badArgError);

        // TryResolve 仅校验目标分轨的音频文件，不应触发同表其它缺失曲目的探测或警告。
        var multiLogger = new RecordingLogger();
        var multiRegistry = new CueSheetRegistry(multiLogger);
        TestAudio.CreateWav(Path.Combine(folder, "track1.wav"), seconds: 2);
        var multiCue = Path.Combine(folder, "multi.cue");
        await File.WriteAllTextAsync(multiCue, """
            TITLE "Demo Multi Album"
            FILE "track1.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Demo Track 01"
                INDEX 01 00:00:00
            FILE "missing-track2.wav" WAVE
              TRACK 02 AUDIO
                TITLE "Demo Track 02"
                INDEX 01 00:00:00
            """);

        Assert.True(multiRegistry.TryResolve(MediaPath.ComposeCuePath(multiCue, 1), out var resolved));
        Assert.NotNull(resolved);
        Assert.Equal(1, resolved!.Track.Number);
        Assert.Empty(multiLogger.Warnings);
    }

    // =====================================================================
    // 4. SqliteLibraryRepository & SqlitePlaylistRepository
    // =====================================================================

    [Fact]
    public async Task SqliteLibraryRepository_PreservesRatingOnUpsert_AndUsesExactDirectoryRangeBounds()
    {
        var (_, library, _, _, _, _) = CreateStack();
        var folderPath = _workspace.CreateFolder("repo-bounds");
        var folder = await library.AddFolderAsync(folderPath);

        var trackPath = TestAudio.CreateWav(Path.Combine(folderPath, "Demo_100%", "demo-01.wav"));
        var nestedPath = TestAudio.CreateWav(Path.Combine(folderPath, "Demo_100%", "Sub", "demo-02.wav"));
        var siblingUnderscore = TestAudio.CreateWav(Path.Combine(folderPath, "Demo_100%_Extra", "demo-03.wav"));
        var siblingBracketOpen = TestAudio.CreateWav(Path.Combine(folderPath, "Demo_100%[Open]", "demo-04.wav"));
        var siblingBracketClose = TestAudio.CreateWav(Path.Combine(folderPath, "Demo_100%]Close", "demo-05.wav"));

        Track Make(string p, string title, int rating = 0) => new()
        {
            Path = p,
            FolderId = folder.Id,
            IsInLibrary = true,
            Title = title,
            Artist = "Demo Artist",
            Album = "Demo Album A",
            AlbumArtist = "Demo Artist",
            Rating = rating,
            DurationMs = 2000,
            FileSize = 100,
            ModifiedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            AddedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Codec = "WAV"
        };

        await library.UpsertTracksAsync([
            Make(trackPath, "Demo Track 01", rating: 5),
            Make(nestedPath, "Demo Track 02"),
            Make(siblingUnderscore, "Demo Track 03"),
            Make(siblingBracketOpen, "Demo Track 04"),
            Make(siblingBracketClose, "Demo Track 05")
        ]);

        // Upsert 更新元数据时不得覆盖既有软件态 Rating。
        await library.UpsertTrackAsync(Make(trackPath, "Demo Track 01 Updated", rating: 0));
        var reloaded = await library.GetTrackByPathAsync(trackPath);
        Assert.NotNull(reloaded);
        Assert.Equal("Demo Track 01 Updated", reloaded!.Title);
        Assert.Equal(5, reloaded.Rating);

        // 目录区间查询 [dir + "\\", dir + "]") 应精确命中子项，排除 '[' / ']' / '_' 兄弟目录。
        var targetDir = Path.Combine(folderPath, "Demo_100%");
        var inDir = await library.GetTracksInDirectoryAsync(targetDir);
        Assert.Equal(
            new[] { trackPath, nestedPath }.OrderBy(p => p, StringComparer.OrdinalIgnoreCase),
            inDir.Select(t => t.Path).OrderBy(p => p, StringComparer.OrdinalIgnoreCase));

        await library.MarkTracksMissingUnderFolderAsync(targetDir);
        var remaining = await library.GetLibraryTracksAsync();
        Assert.Equal(
            new[] { siblingUnderscore, siblingBracketOpen, siblingBracketClose }.OrderBy(p => p, StringComparer.OrdinalIgnoreCase),
            remaining.Select(t => t.Path).OrderBy(p => p, StringComparer.OrdinalIgnoreCase));

        // MarkTracksMissingAsync 支持非规范路径（正斜杠），RemoveFolderAsync 事务清除文件夹。
        await library.MarkTracksMissingAsync([siblingUnderscore.Replace('\\', '/')]);
        Assert.Equal(2, await library.GetLibraryTrackCountAsync());

        await library.RemoveFolderAsync(folder.Id);
        Assert.Empty(await library.GetFoldersAsync());
        Assert.Equal(0, await library.GetLibraryTrackCountAsync());
    }

    [Fact]
    public async Task SqlitePlaylistRepository_SinglePassSmartCounts_SnapshotFolderId_AndCleanupOutsideDbLock()
    {
        var (database, library, playlists, _, _, logger) = CreateStack();
        var smartAll = await playlists.CreatePlaylistAsync("Smart All", PlaylistKind.Smart, new SmartPlaylistDefinition());
        var smartArtist = await playlists.CreatePlaylistAsync("Smart Artist", PlaylistKind.Smart, new SmartPlaylistDefinition
        {
            MatchMode = SmartMatchMode.All,
            Rules = [new SmartRule { Field = "artist", Operator = "contains", Value = "Alpha" }]
        });
        var smartMultiRule = await playlists.CreatePlaylistAsync("Smart Multi", PlaylistKind.Smart, new SmartPlaylistDefinition
        {
            MatchMode = SmartMatchMode.All,
            Rules =
            [
                new SmartRule { Field = "year", Operator = "greaterOrEqual", Value = "2024" },
                new SmartRule { Field = "title", Operator = "regex", Value = @"^Demo Track \d{2}$" }
            ]
        });
        var smartNone = await playlists.CreatePlaylistAsync("Smart None", PlaylistKind.Smart, new SmartPlaylistDefinition
        {
            MatchMode = SmartMatchMode.All,
            Rules = [new SmartRule { Field = "genre", Operator = "equals", Value = "NonExistentGenre" }]
        });
        var normal = await playlists.CreatePlaylistAsync("Normal List", PlaylistKind.Normal, null);

        // 空库时单遍聚合 SUM(...) 必须经 COALESCE 返回 0，不能因 NULL 抛异常。
        var emptyCounts = await playlists.GetPlaylistCountsAsync([smartAll, smartArtist, smartMultiRule, smartNone, normal]);
        Assert.Equal(0, emptyCounts[smartAll.Id]);
        Assert.Equal(0, emptyCounts[smartArtist.Id]);
        Assert.Equal(0, emptyCounts[smartMultiRule.Id]);
        Assert.Equal(0, emptyCounts[smartNone.Id]);

        var folderPath = _workspace.CreateFolder("pl-repo");
        var folder = await library.AddFolderAsync(folderPath);
        var t1Path = TestAudio.CreateWav(Path.Combine(folderPath, "t1.wav"));
        var t2Path = TestAudio.CreateWav(Path.Combine(folderPath, "t2.wav"));
        var t3Path = TestAudio.CreateWav(Path.Combine(folderPath, "t3.wav"));

        var t1 = new Track { Path = t1Path, FolderId = folder.Id, IsInLibrary = true, Title = "Demo Track 01", Artist = "Demo Artist Alpha", Album = "Demo Album A", Year = 2025, DurationMs = 2000, Codec = "WAV" };
        var t2 = new Track { Path = t2Path, FolderId = folder.Id, IsInLibrary = true, Title = "Demo Track 02", Artist = "Demo Artist Alpha", Album = "Demo Album A", Year = 2021, DurationMs = 2000, Codec = "WAV" };
        var t3 = new Track { Path = t3Path, FolderId = folder.Id, IsInLibrary = true, Title = "Bonus Outro", Artist = "Demo Artist Beta", Album = "Demo Album B", Year = 2025, DurationMs = 2000, Codec = "WAV" };
        await library.UpsertTracksAsync([t1, t2, t3]);
        await playlists.AddPlaylistItemsAsync(normal.Id, [t1, t2]);

        var counts = await playlists.GetPlaylistCountsAsync([smartAll, smartArtist, smartMultiRule, smartNone, normal]);
        Assert.Equal(3, counts[smartAll.Id]);
        Assert.Equal(2, counts[smartArtist.Id]);
        Assert.Equal(1, counts[smartMultiRule.Id]);
        Assert.Equal(0, counts[smartNone.Id]);
        Assert.Equal(2, counts[normal.Id]);

        // SnapshotTrackColumns 必须回填 t.Id 与 t.FolderId。
        var normalTracks = await playlists.GetPlaylistTracksAsync(normal);
        Assert.Equal(2, normalTracks.Count);
        Assert.All(normalTracks, t =>
        {
            Assert.True(t.Id > 0);
            Assert.Equal(folder.Id, t.FolderId);
        });

        // RemoveMissingPlaylistItemsAsync 在磁盘探测前已释放读连接，随后仅在有缺失项时开写连接删除。
        var probedPaths = new List<string>();
        var customResolver = new CallbackMediaResolver(p =>
        {
            probedPaths.Add(p);
            return !string.Equals(p, t2Path, StringComparison.OrdinalIgnoreCase);
        });
        var customPlaylists = new SqlitePlaylistRepository(database, logger, customResolver);
        var removed = await customPlaylists.RemoveMissingPlaylistItemsAsync(normal.Id);
        Assert.Equal(1, removed);
        Assert.Equal(2, probedPaths.Count);
        Assert.Equal([t1Path], (await customPlaylists.GetPlaylistTracksAsync(normal)).Select(t => t.Path));
    }

    // =====================================================================
    // 5. FileCoverCache & FileWaveformCache
    // =====================================================================

    [Fact]
    public async Task FileCoverCache_CleansStaleExtension_CachesAlbumNegatives_AndHandlesConcurrentInvalidate()
    {
        var logger = new RecordingLogger();
        var cacheDir = _workspace.Combine("cover-cache-a");
        var cache = new FileCoverCache(cacheDir, logger);
        var tags = new TagLibTagService(logger);

        // 1. 同一单曲键封面从 JPEG 换成 PNG 时，旧 .jpg 必须被清理，Resolve 返回新 .png。
        var trackPath = TestAudio.CreateWav(_workspace.Combine("cover-ext", "demo-01.wav"));
        byte[] fakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01];
        tags.Write(trackPath, new TagEditModel { Title = "Demo Track 01", NewCoverBytes = fakeJpeg, NewCoverMime = "image/jpeg" });
        var fileKey = CoverKeyFactory.ForTrack(trackPath, string.Empty, "Demo Artist");
        var info1 = new FileInfo(trackPath);
        var firstCover = await cache.EnsureAsync(new CoverRequest(trackPath, fileKey, info1.LastWriteTimeUtc, info1.Length));
        Assert.NotNull(firstCover);
        Assert.EndsWith(".jpg", firstCover!, StringComparison.OrdinalIgnoreCase);

        tags.Write(trackPath, new TagEditModel { Title = "Demo Track 01", NewCoverBytes = TestAudio.CoverBytes(), NewCoverMime = "image/png" });
        TestAudio.Touch(trackPath);
        var info2 = new FileInfo(trackPath);
        var secondCover = await cache.EnsureAsync(new CoverRequest(trackPath, fileKey, info2.LastWriteTimeUtc, info2.Length));
        Assert.NotNull(secondCover);
        Assert.EndsWith(".png", secondCover!, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(firstCover));
        Assert.Equal(secondCover, cache.Resolve(fileKey));

        // 2. album_* 负缓存记录同专辑多首已检曲目，避免反复颠簸；目录新增 cover.png 后自动拾取。
        var albumDir = _workspace.CreateFolder("album-neg");
        var s1 = TestAudio.CreateWav(Path.Combine(albumDir, "01.wav"));
        var s2 = TestAudio.CreateWav(Path.Combine(albumDir, "02.wav"));
        var albumKey = CoverKeyFactory.ForTrack(s1, "Demo Album A", "Demo Artist");
        var s1Info = new FileInfo(s1);
        var s2Info = new FileInfo(s2);

        Assert.Null(await cache.EnsureAsync(new CoverRequest(s1, albumKey, s1Info.LastWriteTimeUtc, s1Info.Length)));
        Assert.Null(await cache.EnsureAsync(new CoverRequest(s2, albumKey, s2Info.LastWriteTimeUtc, s2Info.Length)));
        var noneFile = Path.Combine(cache.CoversDirectory, albumKey + ".none");
        var noneLines = (await File.ReadAllTextAsync(noneFile)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, noneLines.Length);

        await File.WriteAllBytesAsync(Path.Combine(albumDir, "cover.png"), TestAudio.CoverBytes());
        Directory.SetLastWriteTimeUtc(albumDir, DateTime.UtcNow.AddSeconds(5));
        var pickedUp = await cache.EnsureAsync(new CoverRequest(s1, albumKey, s1Info.LastWriteTimeUtc, s1Info.Length));
        Assert.NotNull(pickedUp);
        Assert.False(File.Exists(noneFile));

        // 3. 并发 EnsureAsync 与 Invalidate 不得抛 FileNotFoundException / IOException。
        var tasks = Enumerable.Range(0, 24).Select(i => Task.Run(async () =>
        {
            if (i % 2 == 0)
            {
                await cache.EnsureAsync(new CoverRequest(s1, albumKey, s1Info.LastWriteTimeUtc, s1Info.Length));
            }
            else
            {
                cache.Invalidate(albumKey);
            }
        }));
        await Task.WhenAll(tasks);

        // 4. RelocateAsync 覆盖目标目录既有同名文件并在迁移后切换目录。
        Assert.NotNull(await cache.EnsureAsync(new CoverRequest(s1, albumKey, s1Info.LastWriteTimeUtc, s1Info.Length)));
        var relocateTarget = _workspace.Combine("cover-cache-b");
        Directory.CreateDirectory(relocateTarget);
        await File.WriteAllBytesAsync(Path.Combine(relocateTarget, albumKey + ".png"), [1, 2, 3]);
        await cache.RelocateAsync(relocateTarget);
        Assert.Equal(relocateTarget, cache.CoversDirectory);
        var relocatedPath = cache.Resolve(albumKey);
        Assert.NotNull(relocatedPath);
        Assert.Equal(TestAudio.CoverBytes(), await File.ReadAllBytesAsync(relocatedPath!));
    }

    [Fact]
    public async Task FileWaveformCache_NormalizesPathKey_AndHandlesConcurrentRelocateAndTrim()
    {
        var logger = new RecordingLogger();
        var dirA = _workspace.Combine("wf-a");
        var dirB = _workspace.Combine("wf-b");
        var cache = new FileWaveformCache(dirA, logger);
        var mediaDir = _workspace.CreateFolder("wf-media");
        var wav = WaveformTestAudio.WriteSine(Path.Combine(mediaDir, "demo-01.wav"), 0.5, 440);
        var peaks = CreateCompletePeaks(60);

        await cache.SaveAsync(wav, peaks);
        var altForm = wav.Replace('\\', '/').ToUpperInvariant();
        var loaded = await cache.TryLoadAsync(altForm);
        Assert.NotNull(loaded);
        Assert.Equal(60, loaded!.ColumnCount);

        // 并发写入、读取、裁剪与目录迁移不得抛出未处理异常，迁移后缓存仍可读。
        var wav2 = WaveformTestAudio.WriteSine(Path.Combine(mediaDir, "demo-02.wav"), 0.5, 660);
        await Task.WhenAll(
            cache.SaveAsync(wav2, peaks),
            cache.TryLoadAsync(wav),
            cache.TrimAsync(),
            cache.RelocateAsync(dirB));

        Assert.Equal(dirB, cache.Directory);
        Assert.NotNull(await cache.TryLoadAsync(wav));
        Assert.NotNull(await cache.TryLoadAsync(wav2));
    }

    // =====================================================================
    // 6. FileOperationService, LibraryFileWatcher & TagSuggestionService
    // =====================================================================

    [Fact]
    public async Task FileOperationService_CrossVolumeMove_ReadOnlyFile_SucceedsAndRollsBackWhenLocked()
    {
        var logger = new RecordingLogger();
        var crossVolume = new FileOperationService(logger, new NoopRecycleBin(), (_, _) => false);

        // 1. 未锁定的只读文件跨卷移动：应成功（与同卷 File.Move 行为一致），且目标保留只读属性。
        var srcDir = _workspace.CreateFolder("ro-move-src");
        var dstDir = _workspace.CreateFolder("ro-move-dst");
        var unlockedSource = Path.Combine(srcDir, "demo-readonly.wav");
        File.WriteAllText(unlockedSource, "demo-audio-content");
        File.SetAttributes(unlockedSource, FileAttributes.ReadOnly);
        _readOnlyPaths.Add(unlockedSource);

        var okResult = await crossVolume.MoveAsync([unlockedSource], dstDir);
        var okItem = Assert.Single(okResult.Items);
        Assert.True(okItem.Succeeded, okItem.Error);
        Assert.NotNull(okItem.TargetPath);
        Assert.False(File.Exists(unlockedSource));
        Assert.True(File.Exists(okItem.TargetPath));
        _readOnlyPaths.Add(okItem.TargetPath!);
        Assert.NotEqual(0, (int)(File.GetAttributes(okItem.TargetPath!) & FileAttributes.ReadOnly));

        // 2. 被占用的只读文件跨卷移动失败时：应剥离目标只读属性并彻底回滚删除目标，同时保留源文件只读属性。
        var lockedSource = Path.Combine(srcDir, "demo-readonly-locked.wav");
        File.WriteAllText(lockedSource, "locked-content");
        File.SetAttributes(lockedSource, FileAttributes.ReadOnly);
        _readOnlyPaths.Add(lockedSource);
        var expectedRollbackTarget = Path.Combine(dstDir, "demo-readonly-locked.wav");
        _readOnlyPaths.Add(expectedRollbackTarget);

        using (new FileStream(lockedSource, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failResult = await crossVolume.MoveAsync([lockedSource], dstDir);
            var failItem = Assert.Single(failResult.Items);
            Assert.False(failItem.Succeeded);
            Assert.True(File.Exists(lockedSource));
            Assert.NotEqual(0, (int)(File.GetAttributes(lockedSource) & FileAttributes.ReadOnly));
            Assert.False(File.Exists(expectedRollbackTarget));
        }
    }

    [Fact]
    public void LibraryFileWatcher_RenamedThenDeletedDirectory_EmitsDirectoryChangedForOldPath()
    {
        var logger = new RecordingLogger();
        using var watcher = new LibraryFileWatcher(logger);
        var events = new List<LibraryTrackChangedEventArgs>();
        watcher.Changed += (_, e) => events.Add(e);

        var root = _workspace.CreateFolder("watch-root");
        var args = new RenamedEventArgs(
            WatcherChangeTypes.Renamed,
            root,
            name: "Demo Album Renamed",
            oldName: "Demo Album Original");

        watcher.OnRenamed(root, args);

        var ev = Assert.Single(events);
        Assert.Equal(LibraryChangeKind.DirectoryChanged, ev.Kind);
        Assert.Equal(Path.Combine(root, "Demo Album Original"), ev.Path);
    }

    [Fact]
    public async Task TagSuggestionService_InvalidateDuringInFlightLoad_DoesNotCacheStaleSnapshot()
    {
        var firstLoadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstLoad = new TaskCompletionSource<TagSuggestionValues>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        var repo = new StubSuggestionLibraryRepository(async _ =>
        {
            var current = Interlocked.Increment(ref callCount);
            if (current == 1)
            {
                firstLoadEntered.TrySetResult();
                return await releaseFirstLoad.Task;
            }

            return new TagSuggestionValues(new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                [TagFieldKeys.Artist] = ["Demo Artist Fresh"]
            });
        });

        var service = new TagSuggestionService(repo, new RecordingLogger());
        var firstTask = service.GetAsync();
        await firstLoadEntered.Task;

        // 首次查询在途时触发 Invalidate，随后放行旧快照。
        service.Invalidate();
        releaseFirstLoad.SetResult(new TagSuggestionValues(new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            [TagFieldKeys.Artist] = ["Demo Artist Stale"]
        }));

        var firstResult = await firstTask;
        Assert.Equal(["Demo Artist Stale"], firstResult.Get(TagFieldKeys.Artist));

        // 旧快照不得写入缓存：下一次 GetAsync 必须重新查询拿到新快照。
        var secondResult = await service.GetAsync();
        Assert.Equal(["Demo Artist Fresh"], secondResult.Get(TagFieldKeys.Artist));
        Assert.Equal(2, callCount);
    }

    // =====================================================================
    // Helpers
    // =====================================================================

    private (
        SqliteDatabase Database,
        SqliteLibraryRepository Library,
        SqlitePlaylistRepository Playlists,
        LibraryScanner Scanner,
        CueSheetRegistry CueSheets,
        RecordingLogger Logger) CreateStack()
    {
        var paths = new AppPaths(_workspace.Combine("state", Guid.NewGuid().ToString("N")[..8]));
        paths.EnsureCreated();
        var logger = new RecordingLogger();
        var database = new SqliteDatabase(paths, logger);
        var library = new SqliteLibraryRepository(database, logger);
        library.InitializeAsync().GetAwaiter().GetResult();
        var cueSheets = new CueSheetRegistry(logger);
        var playlists = new SqlitePlaylistRepository(database, logger, new MediaResolver(cueSheets));
        playlists.EnsureDefaultsAsync().GetAwaiter().GetResult();
        var scanner = new LibraryScanner(library, new TagLibTagService(logger), logger, cueSheets);
        return (database, library, playlists, scanner, cueSheets, logger);
    }

    private static string SampleCue(string fileName) => $"""
        PERFORMER "Demo Artist"
        TITLE "Demo Album A"
        FILE "{fileName}" WAVE
          TRACK 01 AUDIO
            TITLE "Demo Track 01"
            INDEX 01 00:00:00
          TRACK 02 AUDIO
            TITLE "Demo Track 02"
            INDEX 01 00:02:00
        """;

    private static WaveformPeaks CreateCompletePeaks(int columnCount)
    {
        var height = new byte[columnCount];
        var low = new byte[columnCount];
        var mid = new byte[columnCount];
        var high = new byte[columnCount];
        for (var i = 0; i < columnCount; i++)
        {
            height[i] = 128;
            low[i] = 85;
            mid[i] = 85;
            high[i] = 85;
        }

        return new WaveformPeaks
        {
            ColumnsPerSecond = WaveformMath.ColumnsPerSecond,
            ColumnCount = columnCount,
            ValidCount = columnCount,
            Duration = TimeSpan.FromSeconds(0.5),
            SampleRate = 44100,
            FloorDb = -40f,
            CeilingDb = -3f,
            Height = height,
            Low = low,
            Mid = mid,
            High = high
        };
    }

    private sealed class CallbackMediaResolver : IMediaResolver
    {
        private readonly Func<string, bool> _exists;

        public CallbackMediaResolver(Func<string, bool> exists) => _exists = exists;

        public bool Exists(string storagePath) => _exists(storagePath);
        public bool IsContainerTrack(string storagePath) => false;
        public string ResolvePlayablePath(string storagePath) => storagePath;
        public bool TryGetContainerTrack(string storagePath, out ContainerTrackInfo info)
        {
            info = null!;
            return false;
        }
    }

    private sealed class NoopRecycleBin : IRecycleBin
    {
        public bool TryDelete(string path) => false;
    }

    private sealed class StubSuggestionLibraryRepository : ILibraryRepository
    {
        private readonly Func<CancellationToken, Task<TagSuggestionValues>> _loader;

        public StubSuggestionLibraryRepository(Func<CancellationToken, Task<TagSuggestionValues>> loader) =>
            _loader = loader;

        public Task<TagSuggestionValues> GetTagSuggestionValuesAsync(
            int limitPerField = TagSuggestionValues.DefaultLimit,
            CancellationToken cancellationToken = default) =>
            _loader(cancellationToken);

        public Task InitializeAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<LibraryFolder>> GetFoldersAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LibraryFolder> AddFolderAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveFolderAsync(long folderId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Track>> GetLibraryTracksAsync(long? folderId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> GetLibraryTrackCountAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> GetIncompleteTrackCountAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Track>> GetTracksInFolderAsync(string folderPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Track>> GetTracksInDirectoryAsync(string directoryPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TrackState>> GetTrackStatesAsync(long? folderId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Track?> GetTrackByPathAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, Track>> GetTracksByPathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpsertTrackAsync(Track track, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpsertTracksAsync(IReadOnlyList<Track> tracks, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task MarkTrackMissingAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task MarkTracksMissingAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateTrackPathAsync(string oldPath, string newPath, long? folderId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task MarkTracksMissingUnderFolderAsync(string folderPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateFolderScanTimeAsync(long folderId, DateTime scannedAtUtc, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RecordPlaybackAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<long, int>> GetFolderTrackCountsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> PurgeMissingTracksAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
