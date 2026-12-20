using System.Text.Json;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.Tests;

public sealed class ChordCoreTests
{
    // =====================================================================
    // ChordSymbolParser
    // =====================================================================

    [Theory]
    [InlineData("N")]
    [InlineData("X")]
    [InlineData("N.C.")]
    [InlineData("")]
    [InlineData("   ")]
    public void SymbolParser_RecognizesNoChord(string input)
    {
        var parsed = ChordSymbolParser.Parse(input);
        Assert.True(parsed.IsNoChord);
    }

    [Theory]
    [InlineData("F:maj7", 5, "maj7", null)]
    [InlineData("G:maj/3", 7, "maj", 11)]     // G/B
    [InlineData("F:maj/2", 5, "maj", 7)]      // F/G
    [InlineData("A:min/b7", 9, "min", 7)]     // Am/G
    [InlineData("E:7/3", 4, "7", 8)]          // E7/G#
    [InlineData("F#:hdim7", 6, "hdim7", null)]
    [InlineData("C:sus4(b7)", 0, "sus4(b7)", null)]
    [InlineData("C:sus4(b7,9)", 0, "sus4(b7,9)", null)]
    [InlineData("D:min(9)", 2, "min(9)", null)]
    [InlineData("Bb:maj6(9)", 10, "maj6(9)", null)]
    [InlineData("G/B", 7, "maj", 11)]         // 流行简写斜杠低音
    [InlineData("F#m7b5", 6, "hdim7", null)]  // 流行简写半减七
    [InlineData("C6/9", 0, "maj6(9)", null)]  // 6/9 不能误拆成斜杠低音
    [InlineData("C:maj/1", 0, "maj", null)]   // 低音等于根音不保留冗余斜杠
    public void SymbolParser_ParsesHarteAndPopularChords(string symbol, int expectedRoot, string expectedQuality, int? expectedBass)
    {
        var parsed = ChordSymbolParser.Parse(symbol);
        Assert.False(parsed.IsNoChord);
        Assert.Equal(expectedRoot, parsed.RootPitchClass);
        Assert.Equal(expectedQuality, parsed.RawQuality);
        Assert.Equal(expectedBass, parsed.BassPitchClass);
    }

    // =====================================================================
    // ChordKeyHelper & Relative Major mapping
    // =====================================================================

    [Theory]
    [InlineData("C:major", 0, "major", 0, false)]
    [InlineData("A:minor", 9, "minor", 0, false)]
    [InlineData("D:dorian", 2, "dorian", 0, false)]
    [InlineData("E:phrygian", 4, "phrygian", 0, false)]
    [InlineData("F:lydian", 5, "lydian", 0, false)]
    [InlineData("G:mixolydian", 7, "mixolydian", 0, false)]
    [InlineData("B:locrian", 11, "locrian", 0, false)]
    [InlineData("C#:minor", 1, "minor", 4, false)]   // E Major 基准
    [InlineData("C:minor", 0, "minor", 3, true)]     // Eb Major 基准
    [InlineData("Eb:major", 3, "major", 3, true)]
    [InlineData("Db:major", 1, "major", 1, true)]
    public void KeyHelper_MapsModesToRelativeMajor(string keyText, int expectedRoot, string expectedMode, int expectedRelMaj, bool expectedFlats)
    {
        var parsed = ChordKeyHelper.TryParse(keyText);
        Assert.NotNull(parsed);
        Assert.Equal(expectedRoot, parsed.RootPitchClass);
        Assert.Equal(expectedMode, parsed.Mode);
        Assert.Equal(expectedRelMaj, parsed.RelativeMajorPitchClass);
        Assert.Equal(expectedFlats, parsed.PrefersFlats);
    }

    [Fact]
    public void KeyHelper_ModulationDeltaAndBadges_AreSignedAndConcise()
    {
        var eMaj = ChordKeyHelper.TryParse("E:major")!;
        var fMaj = ChordKeyHelper.TryParse("F:major")!;
        var dMaj = ChordKeyHelper.TryParse("D:major")!;
        var cSharpMin = ChordKeyHelper.TryParse("C#:minor")!;

        Assert.Equal(1, ChordKeyHelper.ComputeSignedSemitoneDelta(eMaj.RelativeMajorPitchClass, fMaj.RelativeMajorPitchClass));
        Assert.Equal(-2, ChordKeyHelper.ComputeSignedSemitoneDelta(eMaj.RelativeMajorPitchClass, dMaj.RelativeMajorPitchClass));
        Assert.Equal("F Maj (+1)", ChordKeyHelper.FormatModulationBadge(eMaj, fMaj));
        Assert.Equal("D Maj (-2)", ChordKeyHelper.FormatModulationBadge(eMaj, dMaj));
        // 同关系大调仅切调式，不标 ±0
        Assert.Equal("C#m", ChordKeyHelper.FormatModulationBadge(eMaj, cSharpMin));
    }

    // =====================================================================
    // ChordClassicFormatter
    // =====================================================================

    [Theory]
    [InlineData("F:maj7", "C:major", false, "Fmaj7")]
    [InlineData("G:maj/3", "C:major", false, "G/B")]
    [InlineData("F:maj/2", "C:major", false, "F/G")]
    [InlineData("A:min/b7", "A:minor", false, "Am/G")]
    [InlineData("F#:hdim7", "C:major", false, "F#m7♭5")]
    [InlineData("E:7/3", "A:minor", false, "E7/G#")]
    [InlineData("C:maj9", "C:major", false, "Cmaj9")]
    [InlineData("C:maj9", "C:major", true, "Cmaj7")]
    [InlineData("D:min(9)", "C:major", false, "Dmadd9")]
    [InlineData("D:min(9)", "C:major", true, "Dm")]
    [InlineData("G:sus4(b7,9)", "C:major", false, "G9sus4")]
    [InlineData("G:sus4(b7,9)", "C:major", true, "G7sus4")]
    [InlineData("G:13", "C:major", true, "G7")]
    [InlineData("Ab:maj7", "Eb:major", false, "A♭maj7")]
    [InlineData("N", "C:major", false, "N.C.")]
    public void ClassicFormatter_FormatsFullAndSimplifiedChords(string symbol, string keyText, bool simplified, string expected)
    {
        var key = ChordKeyHelper.TryParse(keyText);
        Assert.Equal(expected, ChordClassicFormatter.Format(symbol, key, simplified));
    }

    // =====================================================================
    // ChordRomanNumeralFormatter (Relative Major)
    // =====================================================================

    [Theory]
    // A 小调严格按关系大调 C 大调记级（J-Pop / ChordTube 规范）
    [InlineData("A:min", "A:minor", ChordRomanStyle.JapaneseUppercase, false, "VIm")]
    [InlineData("F:maj7", "A:minor", ChordRomanStyle.JapaneseUppercase, false, "IVmaj7")]
    [InlineData("G:maj/3", "A:minor", ChordRomanStyle.JapaneseUppercase, false, "V/VII")]
    [InlineData("E:min7", "A:minor", ChordRomanStyle.JapaneseUppercase, false, "IIIm7")]
    [InlineData("F:maj/2", "A:minor", ChordRomanStyle.JapaneseUppercase, false, "IV/V")]
    [InlineData("C:maj/3", "A:minor", ChordRomanStyle.JapaneseUppercase, false, "I/III")]
    [InlineData("A:min/b7", "A:minor", ChordRomanStyle.JapaneseUppercase, false, "VIm/V")]
    [InlineData("E:7/3", "A:minor", ChordRomanStyle.JapaneseUppercase, false, "III7/#V")]
    [InlineData("D:maj/3", "C:major", ChordRomanStyle.JapaneseUppercase, false, "II/#IV")]
    [InlineData("A:7/3", "C:major", ChordRomanStyle.JapaneseUppercase, false, "VI7/#I")]
    [InlineData("F#:hdim7", "C:major", ChordRomanStyle.JapaneseUppercase, false, "#IVm7♭5")]
    [InlineData("G#:dim7", "A:minor", ChordRomanStyle.JapaneseUppercase, false, "#Vdim7")]
    [InlineData("Ab:maj7", "C:major", ChordRomanStyle.JapaneseUppercase, false, "♭VImaj7")]
    [InlineData("Bb:maj", "C:major", ChordRomanStyle.JapaneseUppercase, false, "♭VII")]
    // C# 小调按关系大调 E 大调记级（王道进行）
    [InlineData("A:maj7", "C#:minor", ChordRomanStyle.JapaneseUppercase, false, "IVmaj7")]
    [InlineData("B:maj/3", "C#:minor", ChordRomanStyle.JapaneseUppercase, false, "V/VII")]
    [InlineData("G#:min7", "C#:minor", ChordRomanStyle.JapaneseUppercase, false, "IIIm7")]
    [InlineData("C#:min7", "C#:minor", ChordRomanStyle.JapaneseUppercase, false, "VIm7")]
    // 欧美大小写风格
    [InlineData("D:min7", "C:major", ChordRomanStyle.WesternCase, false, "ii7")]
    [InlineData("A:min7", "A:minor", ChordRomanStyle.WesternCase, false, "vi7")]
    [InlineData("F#:hdim7", "C:major", ChordRomanStyle.WesternCase, false, "#ivø7")]
    [InlineData("G#:dim7", "C:major", ChordRomanStyle.WesternCase, false, "#v°7")]
    [InlineData("F:maj9", "C:major", ChordRomanStyle.WesternCase, true, "IVmaj7")]
    public void RomanFormatter_FormatsRelativeMajorNumeralsAndSlashBass(
        string symbol,
        string keyText,
        ChordRomanStyle style,
        bool simplified,
        string expected)
    {
        var key = ChordKeyHelper.TryParse(keyText);
        Assert.Equal(expected, ChordRomanNumeralFormatter.Format(symbol, key, style, simplified));
    }

    [Fact]
    public void RomanFormatter_HandlesNoChordAndMissingKeyGracefully()
    {
        var key = ChordKeyHelper.TryParse("C:major");
        Assert.Equal("N.C.", ChordRomanNumeralFormatter.Format("N", key));
        Assert.Equal("—", ChordRomanNumeralFormatter.Format("C:maj", null));
    }

    // =====================================================================
    // ChordTimelineQuery
    // =====================================================================

    [Fact]
    public void TimelineQuery_FindsActiveChordKeyModulationsAndVisibleRange()
    {
        var state = new ChordDisplayState(
            HasAnalysis: true,
            IsFromCache: true,
            Chords:
            [
                new(0, 2000, "F:maj7"),
                new(2000, 4000, "G:maj/3"),
                new(4000, 6000, "A:min7"),
                new(6000, 8000, "Gb:maj7")
            ],
            KeySegments:
            [
                new(0, 6000, "A:minor"),
                new(6000, 10000, "Db:major")
            ],
            Downbeats: [new(0, 4, 4), new(2000, 4, 4), new(4000, 4, 4), new(6000, 4, 4)],
            ManualKeyOverride: null,
            EngineId: "sheetsage2-bf16");

        var display = new ChordDisplaySettings();

        var snap1 = ChordTimelineQuery.QueryAt(state, 2500, display);
        Assert.Equal(1, snap1.ActiveChordIndex);
        Assert.Equal(0.25, snap1.ActiveChordProgress, precision: 3);
        Assert.Equal("G/B", snap1.ClassicText);
        Assert.Equal("V/VII", snap1.RomanText);
        Assert.Equal(1, snap1.ModulationCount);

        // 转调到 Db Major 后，Gb:maj7 应自动成为 IVmaj7！
        var snap2 = ChordTimelineQuery.QueryAt(state, 6500, display);
        Assert.Equal(3, snap2.ActiveChordIndex);
        Assert.Equal("G♭maj7", snap2.ClassicText);
        Assert.Equal("IVmaj7", snap2.RomanText);

        // 手动锁定主调后覆盖局部调性，转调计数归零
        var locked = state with { ManualKeyOverride = "C:major" };
        var snapLocked = ChordTimelineQuery.QueryAt(locked, 6500, display);
        Assert.Equal(0, snapLocked.ModulationCount);
        Assert.Equal(0, snapLocked.ActiveKey!.RelativeMajorPitchClass);

        // 可见时间窗切片
        var (first, endExcl) = ChordTimelineQuery.FindVisibleChordRange(state.Chords, 1500, 4500);
        Assert.Equal(0, first);
        Assert.Equal(3, endExcl);
    }

    // =====================================================================
    // ChordMirrorCatalog & Settings normalization / compatibility
    // =====================================================================

    [Fact]
    public void MirrorCatalog_ResolvesChinaOfficialAndCustomPresets()
    {
        var china = ChordMirrorCatalog.Resolve(new ChordEngineSettings { MirrorPreset = ChordMirrorPreset.ChinaMirror });
        Assert.Contains(ChordMirrorCatalog.ChinaPrimaryPypiIndex, china.PypiIndexUrls);
        Assert.Contains(ChordMirrorCatalog.ChinaFallbackPypiIndex, china.PypiIndexUrls);
        Assert.Equal(ChordMirrorCatalog.ChinaPythonStandaloneMirror, china.PythonInstallMirrorUrl);
        Assert.Equal(ChordMirrorCatalog.ChinaPrimaryPytorchCu126Index, china.PytorchIndexUrl);
        Assert.Equal(ChordMirrorCatalog.ChinaFallbackPytorchCu126FindLinks, china.PytorchFallbackFindLinksUrl);
        Assert.Equal(ChordMirrorCatalog.ChinaHuggingFaceEndpoint, china.HuggingFaceEndpoint);

        var official = ChordMirrorCatalog.Resolve(new ChordEngineSettings { MirrorPreset = ChordMirrorPreset.Official });
        Assert.Equal([ChordMirrorCatalog.OfficialPypiIndex], official.PypiIndexUrls);
        Assert.Null(official.PythonInstallMirrorUrl);
        Assert.Equal(ChordMirrorCatalog.OfficialPytorchCu126Index, official.PytorchIndexUrl);
        Assert.Equal(ChordMirrorCatalog.OfficialHuggingFaceEndpoint, official.HuggingFaceEndpoint);

        var custom = ChordMirrorCatalog.Resolve(new ChordEngineSettings
        {
            MirrorPreset = ChordMirrorPreset.Custom,
            CustomHuggingFaceEndpoint = "https://my-hf.example.com/",
            CustomPypiIndexUrl = "not-a-url" // 非法 URL 应清洗并回退国内镜像
        });
        Assert.Equal("https://my-hf.example.com", custom.HuggingFaceEndpoint);
        Assert.Equal(ChordMirrorCatalog.ChinaPrimaryPypiIndex, custom.PypiIndexUrls[0]);
    }

    [Fact]
    public void MirrorCatalog_BuildsProxyEnvironmentOverrides()
    {
        var direct = ChordMirrorCatalog.BuildProxyEnvironmentOverrides(new NetworkSettings { ProxyMode = WebProxyMode.Direct });
        Assert.True(direct.ContainsKey("HTTPS_PROXY"));
        Assert.Null(direct["HTTPS_PROXY"]);

        var custom = ChordMirrorCatalog.BuildProxyEnvironmentOverrides(new NetworkSettings
        {
            ProxyMode = WebProxyMode.Custom,
            CustomProxyUrl = "http://127.0.0.1:7890"
        });
        Assert.Equal("http://127.0.0.1:7890", custom["HTTPS_PROXY"]);
        Assert.Equal("http://127.0.0.1:7890", custom["HTTP_PROXY"]);

        var sys = ChordMirrorCatalog.BuildProxyEnvironmentOverrides(new NetworkSettings { ProxyMode = WebProxyMode.System });
        Assert.Empty(sys);
    }

    [Fact]
    public void VisualizationAndChordSettings_NormalizeAndSurviveLegacyJson()
    {
        // 旧版 settings.json 没有 nowPlayingKind / chords / chordEngine 字段时必须安全回落默认值
        const string legacyJson = """{"visualization":{"kind":"Spectrum"}}""";
        var parsed = JsonSerializer.Deserialize<AppSettings>(legacyJson, JsonDefaults.Options)!;
        parsed.Visualization = VisualizationSettings.Normalize(parsed.Visualization);
        parsed.ChordEngine = ChordEngineSettings.Normalize(parsed.ChordEngine);

        Assert.Equal(NowPlayingVisualizerKind.FollowGlobal, parsed.Visualization.NowPlayingKind);
        Assert.Equal(NowPlayingVisualizerKind.Spectrum, parsed.Visualization.ResolveNowPlayingKind());
        Assert.Equal(ChordLayoutMode.MeasureGrid, parsed.Visualization.Chords.LayoutMode);
        Assert.Equal(ChordRomanStyle.JapaneseUppercase, parsed.Visualization.Chords.RomanStyle);
        Assert.Equal(ChordPrimaryLine.ClassicFirst, parsed.Visualization.Chords.PrimaryLine);
        Assert.Equal(ChordMirrorPreset.ChinaMirror, parsed.ChordEngine.MirrorPreset);
        Assert.Equal(60, parsed.ChordEngine.IdleUnloadSeconds);

        // Chords 模式独立于全局右侧栏 Kind
        parsed.Visualization.Kind = VisualizerKind.None;
        parsed.Visualization.NowPlayingKind = NowPlayingVisualizerKind.Chords;
        Assert.Equal(NowPlayingVisualizerKind.Chords, parsed.Visualization.ResolveNowPlayingKind());

        // 非法枚举与越界值被 Normalize 兜底
        parsed.Visualization.NowPlayingKind = (NowPlayingVisualizerKind)99;
        parsed.Visualization.Chords.LayoutMode = (ChordLayoutMode)99;
        parsed.ChordEngine.MirrorPreset = (ChordMirrorPreset)99;
        parsed.ChordEngine.IdleUnloadSeconds = -50;
        VisualizationSettings.Normalize(parsed.Visualization);
        ChordEngineSettings.Normalize(parsed.ChordEngine);
        Assert.Equal(NowPlayingVisualizerKind.FollowGlobal, parsed.Visualization.NowPlayingKind);
        Assert.Equal(ChordLayoutMode.MeasureGrid, parsed.Visualization.Chords.LayoutMode);
        Assert.Equal(ChordMirrorPreset.ChinaMirror, parsed.ChordEngine.MirrorPreset);
        Assert.Equal(0, parsed.ChordEngine.IdleUnloadSeconds);

        // 新增显存释放挡位（5 分钟、10 分钟、程序关闭前都保留 -1）与旧版 preAnalyzeNextTrack 字段兼容跳过
        const string legacyWithRemovedField = """{"chordEngine":{"idleUnloadSeconds":-1,"preAnalyzeNextTrack":true}}""";
        var parsedKeep = JsonSerializer.Deserialize<AppSettings>(legacyWithRemovedField, JsonDefaults.Options)!;
        ChordEngineSettings.Normalize(parsedKeep.ChordEngine);
        Assert.Equal(ChordEngineSettings.KeepUntilExit, parsedKeep.ChordEngine.IdleUnloadSeconds);

        parsedKeep.ChordEngine.IdleUnloadSeconds = 300;
        Assert.Equal(300, ChordEngineSettings.Normalize(parsedKeep.ChordEngine).IdleUnloadSeconds);
        parsedKeep.ChordEngine.IdleUnloadSeconds = 600;
        Assert.Equal(600, ChordEngineSettings.Normalize(parsedKeep.ChordEngine).IdleUnloadSeconds);
        parsedKeep.ChordEngine.IdleUnloadSeconds = 999;
        Assert.Equal(600, ChordEngineSettings.Normalize(parsedKeep.ChordEngine).IdleUnloadSeconds);
    }

    // =====================================================================
    // Passing Diminished Degrees & ChordMeasureGridBuilder (Section Alignment)
    // =====================================================================

    [Theory]
    [InlineData("C#:dim7", "C:major", "#Idim7")]
    [InlineData("D#:dim7", "C:major", "#IIdim7")]
    [InlineData("F#:dim7", "C:major", "#IVdim7")]
    [InlineData("G#:dim7", "C:major", "#Vdim7")]
    [InlineData("Db:maj7", "C:major", "♭IImaj7")]
    [InlineData("Eb:maj7", "C:major", "♭IIImaj7")]
    public void RomanFormatter_PassingDiminishedVsBorrowedFlats_SpelledMusically(
        string symbol, string keyText, string expected)
    {
        var key = ChordKeyHelper.TryParse(keyText);
        Assert.Equal(expected, ChordRomanNumeralFormatter.Format(symbol, key, ChordRomanStyle.JapaneseUppercase));
    }

    [Fact]
    public void MeasureGridBuilder_AlignsSectionsAndModulationsToRowStarts_HandlesAnacrusisAndContinuations()
    {
        // 500ms 弱起 + 6 个 2000ms 小节：Intro (Bars 1-2), Verse 1 (Bars 3-4), Chorus (Bars 5-6, 转调 D♭)
        var state = new ChordDisplayState(
            HasAnalysis: true,
            IsFromCache: true,
            Chords:
            [
                new(0, 500, "N"),
                new(500, 1500, "F:maj7"),
                new(1500, 2500, "G:maj"),
                new(2500, 5000, "A:min7"), // 跨 Bar 2 延续到 Bar 3 的前 500ms
                new(5000, 6500, "E:7/3"),
                new(6500, 8500, "D:min7"),
                new(8500, 10500, "Gb:maj7"),
                new(10500, 12500, "Db:maj7")
            ],
            KeySegments:
            [
                new(0, 8500, "A:minor"),
                new(8500, 12500, "Db:major")
            ],
            Downbeats:
            [
                new(500, 4, 4),
                new(2500, 4, 4),
                new(4500, 4, 4),
                new(6500, 4, 4),
                new(8500, 4, 4),
                new(10500, 4, 4)
            ],
            ManualKeyOverride: null,
            EngineId: "sheetsage2-bf16",
            Sections:
            [
                new(520, 4480, "intro"),   // 稍偏离强拍，应吸附到 Bar 0/1
                new(4530, 8480, "verse"),  // 吸附到 Bar 3 (4500ms)
                new(8510, 12500, "chorus") // 吸附到 Bar 5 (8500ms) 且触发转调
            ]);

        var grid = ChordMeasureGridBuilder.Build(state, new ChordDisplaySettings());
        Assert.True(grid.HasStructureSections);
        Assert.Equal(3, grid.Sections.Count);

        // 第一段：弱起 + Bar 1 + Bar 2，带初始 Key 徽章
        var intro = grid.Sections[0];
        Assert.Equal("前奏 · Intro", intro.DisplayLabel);
        Assert.False(intro.IsModulation);
        Assert.Contains("A Minor", intro.KeyBadgeText);
        Assert.Equal(3, intro.Measures.Count);
        Assert.True(intro.Measures[0].IsAnacrusis);
        Assert.Equal(0, intro.Measures[0].BarNumber);
        Assert.Equal(1, intro.Measures[1].BarNumber);
        Assert.True(intro.Measures[1].ShowTimeSignature);

        // 第二段：主歌首小节（Bar 3）严格在新段第 0 位，且延续和弦 Am7 标记 IsContinuation = true
        var verse = grid.Sections[1];
        Assert.Equal("主歌 · Verse", verse.DisplayLabel);
        Assert.Equal(3, verse.Measures[0].BarNumber);
        Assert.Equal(2, verse.Measures[0].Slots.Count);
        Assert.True(verse.Measures[0].Slots[0].IsContinuation);
        Assert.Equal("Am7", verse.Measures[0].Slots[0].ClassicText);
        Assert.Equal("VIm7", verse.Measures[0].Slots[0].RomanText);
        Assert.Equal("E7/G#", verse.Measures[0].Slots[1].ClassicText);
        Assert.Equal("III7/#V", verse.Measures[0].Slots[1].RomanText);

        // 第三段：副歌 + 升半音转调徽章
        var chorus = grid.Sections[2];
        Assert.Equal("副歌 · Chorus", chorus.DisplayLabel);
        Assert.True(chorus.IsModulation);
        Assert.Contains("+1", chorus.KeyBadgeText);
        Assert.Equal(5, chorus.Measures[0].BarNumber);
        Assert.Equal("G♭maj7", chorus.Measures[0].Slots[0].ClassicText);
        Assert.Equal("IVmaj7", chorus.Measures[0].Slots[0].RomanText);

        // 二分定位小节索引
        Assert.Equal(0, ChordMeasureGridBuilder.FindMeasureIndexAt(grid.AllMeasures, 200));
        Assert.Equal(3, ChordMeasureGridBuilder.FindMeasureIndexAt(grid.AllMeasures, 5200));
        Assert.Equal(5, ChordMeasureGridBuilder.FindMeasureIndexAt(grid.AllMeasures, 9000));
    }

    [Fact]
    public void MeasureGridBuilder_NumbersRepeatedSectionsAndFallsBackWithoutDownbeats()
    {
        var state = new ChordDisplayState(
            HasAnalysis: true,
            IsFromCache: true,
            Chords:
            [
                new(0, 2000, "C:maj"),
                new(2000, 4000, "G:maj"),
                new(4000, 6000, "A:min"),
                new(6000, 8000, "F:maj")
            ],
            KeySegments: [new(0, 8000, "C:major")],
            Downbeats: [],
            ManualKeyOverride: null,
            EngineId: "sheetsage2-bf16",
            Sections:
            [
                new(0, 2000, "verse"),
                new(2000, 4000, "chorus"),
                new(4000, 6000, "verse"),
                new(6000, 8000, "chorus")
            ]);

        var grid = ChordMeasureGridBuilder.Build(state, new ChordDisplaySettings());
        Assert.Equal(4, grid.AllMeasures.Count);
        Assert.Equal(4, grid.Sections.Count);
        Assert.Equal("主歌 · Verse 1", grid.Sections[0].DisplayLabel);
        Assert.Equal("副歌 · Chorus 1", grid.Sections[1].DisplayLabel);
        Assert.Equal("主歌 · Verse 2", grid.Sections[2].DisplayLabel);
        Assert.Equal("副歌 · Chorus 2", grid.Sections[3].DisplayLabel);
    }

    // =====================================================================
    // Tsumugi-Chords 62-Quality Vocabulary, Blackadder Chords & 9 Key Modes
    // =====================================================================

    [Fact]
    public void All62TsumugiQualities_ParseAndFormatInFullSimplifiedAndRomanModes()
    {
        // Exact 62-quality vocabulary from anime-song/Tsumugi-Chords (tsumugi_chords/theory.py QUALITIES).
        string[] tsumugiQualities =
        [
            "5", "", "-5", "m", "dim", "aug", "sus2", "sus4",
            "6", "7", "M7", "m6", "m7", "mM7", "7-5", "m7-5",
            "aug7", "augM7", "7sus4", "dim7", "add9", "madd9", "69",
            "7(9)", "7(13)", "7(b9)", "7(#9)", "7(#11)", "7(b13)", "7-5(b13)",
            "M7(9)", "M7(b9)", "M7(13)", "M7(#11)", "m69",
            "m7(9)", "m7(11)", "m7(13)", "m7(b9)", "mM7(9)", "mM7(13)",
            "aug7(9)", "augM7(#9)", "add9(#11)", "m7-5(b9)",
            "7(9,13)", "7(9,b13)", "7(9,#11)", "7(b9,#9)", "7(b9,13)", "7(b9,b13)", "7(b9,#11)",
            "7(#9,13)", "7(#9,b13)", "7(#11,13)",
            "m7(9,11)", "m7(9,13)", "M7(9,13)", "M7(9,#11)",
            "7(9,#11,13)", "7(9,#11,b13)", "M7(9,#11,13)"
        ];

        Assert.Equal(62, tsumugiQualities.Length);
        var key = ChordKeyHelper.TryParse("C:major")!;

        foreach (var q in tsumugiQualities)
        {
            var symbol = "C" + q;
            var parsed = ChordSymbolParser.Parse(symbol);
            Assert.False(parsed.IsNoChord, $"Quality '{q}' failed to parse.");
            Assert.Equal(0, parsed.RootPitchClass);

            var classicFull = ChordClassicFormatter.Format(parsed, key, simplified: false);
            var classicSimple = ChordClassicFormatter.Format(parsed, key, simplified: true);
            var romanJp = ChordRomanNumeralFormatter.Format(parsed, key, ChordRomanStyle.JapaneseUppercase, simplified: false);
            var romanWest = ChordRomanNumeralFormatter.Format(parsed, key, ChordRomanStyle.WesternCase, simplified: false);

            Assert.StartsWith("C", classicFull);
            Assert.StartsWith("C", classicSimple);
            Assert.DoesNotContain("N.C.", classicFull);
            Assert.False(string.IsNullOrWhiteSpace(romanJp));
            Assert.False(string.IsNullOrWhiteSpace(romanWest));
        }
    }

    [Theory]
    // Blackadder / 增三斜杠和弦（完整与精简模式均保留 aug 与低音）
    [InlineData("Eaug/F#", "C:major", false, "Eaug/F#", "IIIaug/#IV", "III+/#IV")]
    [InlineData("Eaug/F#", "C:major", true, "Eaug/F#", "IIIaug/#IV", "III+/#IV")]
    [InlineData("Daug/E", "F#:major", false, "Daug/E", "♭VIaug/♭VII", "♭VI+/♭VII")]
    [InlineData("Daug/E", "F#:major", true, "Daug/E", "♭VIaug/♭VII", "♭VI+/♭VII")]
    [InlineData("Caug7(9)", "C:major", false, "Caug9", "Iaug9", "I+9")]
    [InlineData("Caug7(9)", "C:major", true, "Caug7", "Iaug7", "I+7")]
    [InlineData("CaugM7(#9)", "C:major", false, "CaugM7(#9)", "IaugM7(#9)", "I+M7(#9)")]
    [InlineData("CaugM7(#9)", "C:major", true, "CaugM7", "IaugM7", "I+M7")]
    // Tsumugi 特有基础品质（强力和弦 5、降五 -5、属七降五、半减带降九、6/9 与 Harte 等价记法）
    [InlineData("G5", "C:major", false, "G5", "V5", "V5")]
    [InlineData("C-5", "C:major", false, "C(♭5)", "I(♭5)", "I(♭5)")]
    [InlineData("C:maj(*5,b5)", "C:major", false, "C(♭5)", "I(♭5)", "I(♭5)")]
    [InlineData("G7-5(b13)", "C:major", false, "G7♭5(♭13)", "V7♭5(♭13)", "V7♭5(♭13)")]
    [InlineData("G7-5(b13)", "C:major", true, "G7♭5", "V7♭5", "V7♭5")]
    [InlineData("F#m7-5(b9)", "C:major", false, "F#m7♭5(♭9)", "#IVm7♭5(♭9)", "#ivø7(♭9)")]
    [InlineData("F#m7-5(b9)", "C:major", true, "F#m7♭5", "#IVm7♭5", "#ivø7")]
    [InlineData("C69", "C:major", false, "C6/9", "I6/9", "I6/9")]
    [InlineData("Am69", "C:major", false, "Am6/9", "VIm6/9", "vi6/9")]
    [InlineData("FM7(9,#11,13)", "C:major", false, "Fmaj13(#11)", "IVmaj13(#11)", "IVmaj13(#11)")]
    [InlineData("FM7(9,#11,13)", "C:major", true, "Fmaj7", "IVmaj7", "IVmaj7")]
    public void TsumugiQualitiesAndBlackadderChords_FormatAccurately(
        string symbol,
        string keyText,
        bool simplified,
        string expectedClassic,
        string expectedRomanJp,
        string expectedRomanWest)
    {
        var key = ChordKeyHelper.TryParse(keyText)!;
        Assert.Equal(expectedClassic, ChordClassicFormatter.Format(symbol, key, simplified));
        Assert.Equal(expectedRomanJp, ChordRomanNumeralFormatter.Format(symbol, key, ChordRomanStyle.JapaneseUppercase, simplified));
        Assert.Equal(expectedRomanWest, ChordRomanNumeralFormatter.Format(symbol, key, ChordRomanStyle.WesternCase, simplified));
    }

    [Theory]
    [InlineData("A:harmonic_minor", 9, "harmonic_minor", 0, false, "A Harm. Minor (C 基准)")]
    [InlineData("E:phrygian_dominant", 4, "phrygian_dominant", 0, false, "E Phrygian Dom. (C 基准)")]
    [InlineData("F#:harmonic_minor", 6, "harmonic_minor", 9, false, "F# Harm. Minor (A 基准)")]
    [InlineData("C:harmonic_minor", 0, "harmonic_minor", 3, true, "C Harm. Minor (E♭ 基准)")]
    public void KeyHelper_SupportsRefined9ModesIncludingHarmonicMinorAndPhrygianDominant(
        string keyText,
        int expectedRoot,
        string expectedMode,
        int expectedRelMaj,
        bool expectedFlats,
        string expectedDisplayLabel)
    {
        var parsed = ChordKeyHelper.TryParse(keyText);
        Assert.NotNull(parsed);
        Assert.Equal(expectedRoot, parsed.RootPitchClass);
        Assert.Equal(expectedMode, parsed.Mode);
        Assert.Equal(expectedRelMaj, parsed.RelativeMajorPitchClass);
        Assert.Equal(expectedFlats, parsed.PrefersFlats);
        Assert.Equal(expectedDisplayLabel, ChordKeyHelper.FormatDisplayLabel(parsed));
    }

    [Fact]
    public void BeatThisPostProcessor_EstimatesBpmFromChordBeatTimesAndDownbeats()
    {
        // 140 BPM 恒速逐拍序列（每拍 60/140 ≈ 0.42857s，共 64 拍）
        var beats140 = Enumerable.Range(0, 64).Select(i => i * (60.0 / 140.0)).ToArray();
        var est140 = BeatThisPostProcessor.EstimateGlobalBpmFromBeatTimes(beats140, 30.0);
        Assert.True(est140.IsReliable);
        Assert.InRange(est140.Bpm, 139.8, 140.2);
        Assert.False(est140.IsVariableTempoSuspected);

        // 从已缓存小节强拍（4/4 与 7/8 混合，128 BPM）推导 BPM
        var beatSec = 60.0 / 128.0;
        var downbeats = new List<DownbeatMarker>();
        var cursor = 0.0;
        for (var bar = 0; bar < 16; bar++)
        {
            var beatsInBar = bar == 7 ? 7 : 4;
            var den = bar == 7 ? 8 : 4;
            downbeats.Add(new DownbeatMarker((long)Math.Round(cursor * 1000.0), beatsInBar, den));
            cursor += beatsInBar * beatSec;
        }

        var estDb = BeatThisPostProcessor.EstimateGlobalBpmFromDownbeats(downbeats, cursor);
        Assert.True(estDb.IsReliable);
        Assert.InRange(estDb.Bpm, 127.7, 128.3);
    }
}
