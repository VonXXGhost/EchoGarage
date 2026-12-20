using EchoGarage.Core.Models;

namespace EchoGarage.Core.Services;

/// <summary>
/// 罗马数字（按关系大调记级）和弦格式化器（ADR-039 §6.2 &amp; KB-022 §5.2）：
/// <list type="bullet">
/// <item>无论局部调性是大调、小调或其它教会调式，均以关系大调主音为 <c>I</c> 级；</item>
/// <item>斜杠低音同步转为级数（例如 C 调中 <c>G/B → V/VII</c>、<c>F/G → IV/V</c>、<c>E7/G# → III7/#V</c>）；</item>
/// <item>支持日系 / ChordTube 大写风格（默认，<c>IIm7</c>、<c>VIm7</c>、<c>#IVm7♭5</c>）与欧美大小写风格（<c>ii7</c>、<c>vi7</c>、<c>#ivø7</c>）。</item>
/// </list>
/// </summary>
public static class ChordRomanNumeralFormatter
{
    public const string UnknownKeyPlaceholder = "—";

    public static string Format(
        string? symbol,
        ParsedKey? localKey,
        ChordRomanStyle style = ChordRomanStyle.JapaneseUppercase,
        bool simplified = false)
    {
        var parsed = ChordSymbolParser.Parse(symbol);
        return Format(parsed, localKey, style, simplified);
    }

    public static string Format(
        ParsedChord chord,
        ParsedKey? localKey,
        ChordRomanStyle style = ChordRomanStyle.JapaneseUppercase,
        bool simplified = false)
    {
        if (chord.IsNoChord)
        {
            return ChordClassicFormatter.NoChordDisplay;
        }

        if (localKey is null)
        {
            return UnknownKeyPlaceholder;
        }

        var tonic = localKey.RelativeMajorPitchClass;
        var rootDelta = ((chord.RootPitchClass - tonic) % 12 + 12) % 12;
        var isMinorOrDim = IsMinorLikeQuality(chord.RawQuality) || IsDiminishedQuality(chord.RawQuality);

        var rootDegree = FormatRootDegree(rootDelta, chord.RawQuality, style, isMinorOrDim);
        var suffix = FormatQualitySuffix(chord.RawQuality, style, simplified);

        if (chord.BassPitchClass is not { } bassPc)
        {
            return rootDegree + suffix;
        }

        var bassDelta = ((bassPc - tonic) % 12 + 12) % 12;
        var bassDegree = FormatBassDegree(bassDelta, rootDelta, chord.BassIntervalSemitones, chord.RawQuality, style);
        return $"{rootDegree}{suffix}/{bassDegree}";
    }

    private static string FormatRootDegree(int delta, string quality, ChordRomanStyle style, bool isMinorOrDim)
    {
        var isDimOrHalfDim = IsDiminishedQuality(quality);
        var isMin = IsMinorLikeQuality(quality);

        var (accidental, upperNumeral) = delta switch
        {
            0 => (string.Empty, "I"),
            // 经过减七和弦（如 C → C#dim7 → Dm7）用 #I，那不勒斯 / 降二代用 ♭II。
            1 => isDimOrHalfDim ? ("#", "I") : ("♭", "II"),
            2 => (string.Empty, "II"),
            // 经过减七和弦（如 Dm7 → D#dim7 → Em7）用 #II，借用降三大和弦用 ♭III。
            3 => isDimOrHalfDim ? ("#", "II") : ("♭", "III"),
            4 => (string.Empty, "III"),
            5 => (string.Empty, "IV"),
            // 三全音：减/半减/小七（J-Pop 经典 #IVm7b5 / #IVdim7）用 #IV，大三/属七三全音替代用 ♭V。
            6 => (isDimOrHalfDim || isMin) ? ("#", "IV") : ("♭", "V"),
            7 => (string.Empty, "V"),
            // 增五/降六：减七经过和弦（G#dim7→Am）用 #V，大三/大七/属七/小三借用用 ♭VI。
            8 => isDimOrHalfDim ? ("#", "V") : ("♭", "VI"),
            9 => (string.Empty, "VI"),
            10 => ("♭", "VII"),
            11 => (string.Empty, "VII"),
            _ => (string.Empty, "I")
        };

        var numeral = style == ChordRomanStyle.WesternCase && isMinorOrDim
            ? upperNumeral.ToLowerInvariant()
            : upperNumeral;
        return accidental + numeral;
    }

    private static string FormatBassDegree(
        int bassDelta,
        int rootDelta,
        int? bassIntervalSemitones,
        string quality,
        ChordRomanStyle style)
    {
        // 斜杠低音升/降号语境消歧：当低音是副属/大三和弦的大三度（+4 半音）或五度（+7 半音），
        // 或为 Blackadder 增三斜杠和弦（如 C 调的 Eaug/F# → IIIaug/#IV）的 #IV 低音时，优先拼作升号音级。
        var isMajorThirdBass = bassIntervalSemitones == 4;
        var isFifthBass = bassIntervalSemitones == 7;
        var isAugQuality = quality is "aug" or "aug7" or "aug7(9)" or "augmaj7" or "augmaj7(#9)";

        var (accidental, upperNumeral) = bassDelta switch
        {
            0 => (string.Empty, "I"),
            1 => (isMajorThirdBass && rootDelta == 9) ? ("#", "I") : ("♭", "II"),
            2 => (string.Empty, "II"),
            3 => (isMajorThirdBass && rootDelta == 11) ? ("#", "II") : ("♭", "III"),
            4 => (string.Empty, "III"),
            5 => (string.Empty, "IV"),
            6 => ((isMajorThirdBass && rootDelta == 2) || (isFifthBass && rootDelta == 11) || isAugQuality)
                ? ("#", "IV")
                : ("♭", "V"),
            7 => (string.Empty, "V"),
            8 => (isMajorThirdBass && rootDelta == 4) ? ("#", "V") : ("♭", "VI"),
            9 => (string.Empty, "VI"),
            10 => ("♭", "VII"),
            11 => (string.Empty, "VII"),
            _ => (string.Empty, "I")
        };

        // 低音始终代表音阶级数，在日系与欧美常见流行级数谱中通常用大写保持清晰；
        // 欧美学院风下若需要统一低音级数可读性，仍保留大写音级（如 V/VII、III7/#V），避免 "v/vii" 混淆。
        _ = style;
        return accidental + upperNumeral;
    }

    private static string FormatQualitySuffix(string quality, ChordRomanStyle style, bool simplified)
    {
        if (style == ChordRomanStyle.JapaneseUppercase)
        {
            return ChordClassicFormatter.FormatQualitySuffix(quality, simplified);
        }

        // 欧美大小写风格：小三和弦靠小写罗马数字表达 "m"，减和弦用 °，半减七用 ø7，增和弦用 +。
        if (simplified)
        {
            return quality switch
            {
                "5" => "5",
                "maj" or "maj(9)" or "maj(9,#11)" or "min" or "min(9)" => string.Empty,
                "maj(b5)" => "(♭5)",
                "maj7" or "maj9" or "maj9(11)" or "maj9(#11)" or "maj13" or "maj13(#11)" or
                "maj(11)" or "maj7(b9)" or "maj7(13)" or "maj7(#11)" => "maj7",
                "min7" or "min9" or "min11" or "min13" or "min(11)" or
                "min7(11)" or "min7(13)" or "min7(b9)" => "7",
                "7" or "9" or "11" or "13" or "13(#11)" or "9(#11,b13)" or
                "7(13)" or "7(b9)" or "7(#9)" or "7(#11)" or "7(b13)" or
                "7(9,b13)" or "7(9,#11)" or "7(b9,#9)" or "7(b9,13)" or
                "7(b9,b13)" or "7(b9,#11)" or "7(#9,13)" or "7(#9,b13)" or "7(#11,13)" => "7",
                "7(b5)" or "7(b5,b13)" => "7♭5",
                "minmaj7" or "minmaj7(9)" or "minmaj7(13)" => "(maj7)",
                "hdim7" or "hdim7(b9)" => "ø7",
                "dim7" => "°7",
                "dim" => "°",
                "aug" => "+",
                "aug7" or "aug7(9)" => "+7",
                "augmaj7" or "augmaj7(#9)" => "+M7",
                "sus4" => "sus4",
                "sus2" => "sus2",
                "sus4(b7)" or "sus4(b7,9)" => "7sus4",
                "maj6" or "maj6(9)" or "min6" or "min6(9)" => "6",
                _ => quality.Replace('b', '♭')
            };
        }

        return quality switch
        {
            "5" => "5",
            "maj" or "min" => string.Empty,
            "maj(b5)" => "(♭5)",
            "maj7" => "maj7",
            "min7" => "7",
            "7" => "7",
            "7(b5)" => "7♭5",
            "7(b5,b13)" => "7♭5(♭13)",
            "minmaj7" => "(maj7)",
            "minmaj7(9)" => "(maj9)",
            "minmaj7(13)" => "(M7,13)",
            "hdim7" => "ø7",
            "hdim7(b9)" => "ø7(♭9)",
            "dim7" => "°7",
            "dim" => "°",
            "aug" => "+",
            "aug7" => "+7",
            "aug7(9)" => "+9",
            "augmaj7" => "+M7",
            "augmaj7(#9)" => "+M7(#9)",
            "sus4" => "sus4",
            "sus2" => "sus2",
            "sus4(b7)" => "7sus4",
            "sus4(b7,9)" => "9sus4",
            "maj6" or "min6" => "6",
            "maj6(9)" or "min6(9)" => "6/9",
            "maj(9)" or "min(9)" => "add9",
            "maj(9,#11)" => "add9(#11)",
            "maj(11)" => "maj7(11)",
            "min(11)" => "7(11)",
            "9" or "min9" => "9",
            "min7(11)" => "7(11)",
            "min7(13)" => "7(13)",
            "min7(b9)" => "7(♭9)",
            "maj9" => "maj9",
            "maj7(b9)" => "maj7(♭9)",
            "maj7(13)" => "maj7(13)",
            "maj7(#11)" => "maj7(#11)",
            "maj9(#11)" => "maj9(#11)",
            "maj13(#11)" => "maj13(#11)",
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
            "11" or "min11" => "11",
            "maj9(11)" => "maj9(11)",
            "13" or "min13" => "13",
            "13(#11)" => "13(#11)",
            "9(#11,b13)" => "9(#11,♭13)",
            "maj13" => "maj13",
            _ => quality.Replace('b', '♭')
        };
    }

    internal static bool IsMinorLikeQuality(string quality) => quality is
        "min" or "min7" or "min6" or "min9" or "min11" or "min13" or
        "min(9)" or "min(11)" or "min6(9)" or "min7(11)" or "min7(13)" or "min7(b9)" or
        "minmaj7" or "minmaj7(9)" or "minmaj7(13)";

    internal static bool IsDiminishedQuality(string quality) => quality is "dim" or "dim7" or "hdim7" or "hdim7(b9)";
}
