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
}
