using EchoGarage.Core.Models;

namespace EchoGarage.Core.Services;

/// <summary>
/// 经典模式和弦格式化器（ADR-039 §6 &amp; KB-022 §5.1）：
/// 支持完整 / 精简两档视图，结合局部调性决定根音与斜杠低音的升降号拼写。
/// </summary>
public static class ChordClassicFormatter
{
    public const string NoChordDisplay = "N.C.";

    public static string Format(string? symbol, ParsedKey? localKey, bool simplified = false)
    {
        var parsed = ChordSymbolParser.Parse(symbol);
        return Format(parsed, localKey, simplified);
    }

    public static string Format(ParsedChord chord, ParsedKey? localKey, bool simplified = false)
    {
        if (chord.IsNoChord)
        {
            return NoChordDisplay;
        }

        // 优先保留 SheetSage2 已按局部调性修正的原始根音拼写（若无局部调性或用户手动改调则按调性重拼）。
        var preferFlats = localKey?.PrefersFlats ?? false;
        var rootText = localKey is not null
            ? FormatNoteForKey(chord.RootPitchClass, chord.OriginalRootName, localKey)
            : (!string.IsNullOrWhiteSpace(chord.OriginalRootName)
                ? ChordKeyHelper.FormatAsciiNotePretty(chord.OriginalRootName)
                : ChordKeyHelper.FormatPitchClass(chord.RootPitchClass, preferFlats));

        var qualitySuffix = FormatQualitySuffix(chord.RawQuality, simplified);

        if (chord.BassPitchClass is not { } bassPc)
        {
            return rootText + qualitySuffix;
        }

        var bassText = localKey is not null
            ? FormatNoteForKey(bassPc, chord.OriginalBassName, localKey)
            : (!string.IsNullOrWhiteSpace(chord.OriginalBassName)
                ? ChordKeyHelper.FormatAsciiNotePretty(chord.OriginalBassName)
                : ChordKeyHelper.FormatPitchClass(bassPc, preferFlats));

        return $"{rootText}{qualitySuffix}/{bassText}";
    }

    internal static string FormatQualitySuffix(string quality, bool simplified)
    {
        if (simplified)
        {
            return quality switch
            {
                "5" => "5",
                "maj" or "maj(9)" or "maj(9,#11)" => string.Empty,
                "maj(b5)" => "(♭5)",
                "min" or "min(9)" => "m",
                "maj7" or "maj9" or "maj9(11)" or "maj9(#11)" or "maj13" or "maj13(#11)" or
                "maj(11)" or "maj7(b9)" or "maj7(13)" or "maj7(#11)" => "maj7",
                "min7" or "min9" or "min11" or "min13" or "min(11)" or
                "min7(11)" or "min7(13)" or "min7(b9)" => "m7",
                "7" or "9" or "11" or "13" or "13(#11)" or "9(#11,b13)" or
                "7(13)" or "7(b9)" or "7(#9)" or "7(#11)" or "7(b13)" or
                "7(9,b13)" or "7(9,#11)" or "7(b9,#9)" or "7(b9,13)" or
                "7(b9,b13)" or "7(b9,#11)" or "7(#9,13)" or "7(#9,b13)" or "7(#11,13)" => "7",
                "7(b5)" or "7(b5,b13)" => "7♭5",
                "minmaj7" or "minmaj7(9)" or "minmaj7(13)" => "m(maj7)",
                "hdim7" or "hdim7(b9)" => "m7♭5",
                "dim7" => "dim7",
                "dim" => "dim",
                "aug" => "aug",
                "aug7" or "aug7(9)" => "aug7",
                "augmaj7" or "augmaj7(#9)" => "augM7",
                "sus4" => "sus4",
                "sus2" => "sus2",
                "sus4(b7)" or "sus4(b7,9)" => "7sus4",
                "maj6" or "maj6(9)" => "6",
                "min6" or "min6(9)" => "m6",
                _ => quality.Replace('b', '♭')
            };
        }

        return quality switch
        {
            "5" => "5",
            "maj" => string.Empty,
            "maj(b5)" => "(♭5)",
            "min" => "m",
            "maj7" => "maj7",
            "min7" => "m7",
            "7" => "7",
            "7(b5)" => "7♭5",
            "7(b5,b13)" => "7♭5(♭13)",
            "minmaj7" => "m(maj7)",
            "minmaj7(9)" => "m(maj9)",
            "minmaj7(13)" => "mM7(13)",
            "hdim7" => "m7♭5",
            "hdim7(b9)" => "m7♭5(♭9)",
            "dim7" => "dim7",
            "dim" => "dim",
            "aug" => "aug",
            "aug7" => "aug7",
            "aug7(9)" => "aug9",
            "augmaj7" => "augM7",
            "augmaj7(#9)" => "augM7(#9)",
            "sus4" => "sus4",
            "sus2" => "sus2",
            "sus4(b7)" => "7sus4",
            "sus4(b7,9)" => "9sus4",
            "maj6" => "6",
            "min6" => "m6",
            "maj6(9)" => "6/9",
            "min6(9)" => "m6/9",
            "maj(9)" => "add9",
            "min(9)" => "madd9",
            "maj(9,#11)" => "add9(#11)",
            "maj(11)" => "maj7(11)",
            "min(11)" => "m7(11)",
            "9" => "9",
            "maj9" => "maj9",
            "maj7(b9)" => "maj7(♭9)",
            "maj7(13)" => "maj7(13)",
            "maj7(#11)" => "maj7(#11)",
            "maj9(#11)" => "maj9(#11)",
            "maj13(#11)" => "maj13(#11)",
            "min9" => "m9",
            "min7(11)" => "m7(11)",
            "min7(13)" => "m7(13)",
            "min7(b9)" => "m7(♭9)",
            "7(13)" => "7(13)",
            "7(b9)" => "7♭9",
            "7(#9)" => "7#9",
            "7(#11)" => "7(#11)",
            "7(b13)" => "7(♭13)",
            "7(9,b13)" => "9(♭13)",
            "7(9,#11)" => "9(#11)",
            "7(b9,#9)" => "7(♭9,#9)",
            "7(b9,13)" => "7(♭9,13)",
            "7(b9,b13)" => "7(♭9,♭13)",
            "7(b9,#11)" => "7(♭9,#11)",
            "7(#9,13)" => "7(#9,13)",
            "7(#9,b13)" => "7(#9,♭13)",
            "7(#11,13)" => "7(#11,13)",
            "11" => "11",
            "maj9(11)" => "maj9(11)",
            "min11" => "m11",
            "13" => "13",
            "13(#11)" => "13(#11)",
            "9(#11,b13)" => "9(#11,♭13)",
            "maj13" => "maj13",
            "min13" => "m13",
            _ => quality.Replace('b', '♭')
        };
    }

    private static string FormatNoteForKey(int pitchClass, string? originalName, ParsedKey localKey)
    {
        // 如果原始音名与当前 pitchClass 一致且不含怪异重升/重降（如 B# / E# / Cb / Fb），
        // 在同升降号体系下尊重上游拼写（例如 C 大调中的 F#m7b5 或 G#dim7），避免误变成 Gb/Ab。
        if (!string.IsNullOrWhiteSpace(originalName) &&
            ChordKeyHelper.TryParseNotePitchClass(originalName, out var origPc) &&
            origPc == pitchClass &&
            IsCleanAccidentalSpelling(originalName))
        {
            return ChordKeyHelper.FormatAsciiNotePretty(originalName);
        }

        return ChordKeyHelper.FormatPitchClass(pitchClass, localKey.PrefersFlats);
    }

    private static bool IsCleanAccidentalSpelling(string noteName)
    {
        var n = noteName.Trim().Replace('♭', 'b').Replace('♯', '#');
        if (n.Length > 2)
        {
            return false;
        }

        return n is not ("B#" or "E#" or "Cb" or "Fb");
    }
}
