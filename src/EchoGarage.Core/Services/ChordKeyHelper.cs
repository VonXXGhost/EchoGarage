using EchoGarage.Core.Models;

namespace EchoGarage.Core.Services;

/// <summary>
/// 调性解析、关系大调换算（ADR-039 §6.1）、等音偏好与转调半音差计算。
/// 对齐 SheetSage2-Refined / Tsumugi-Chords 的 12 主音 × 9 调式定义
/// （<c>major / dorian / phrygian / lydian / mixolydian / minor / locrian / harmonic_minor / phrygian_dominant</c>）。
/// </summary>
public static class ChordKeyHelper
{
    private static readonly string[] CanonicalMajorNames =
        ["C", "D♭", "D", "E♭", "E", "F", "F#", "G", "A♭", "A", "B♭", "B"];

    private static readonly string[] CanonicalMajorAsciiNames =
        ["C", "Db", "D", "Eb", "E", "F", "F#", "G", "Ab", "A", "Bb", "B"];

    private static readonly string[] CanonicalMinorAsciiNames =
        ["C", "C#", "D", "Eb", "E", "F", "F#", "G", "G#", "A", "Bb", "B"];

    private static readonly string[] SharpPitchNames =
        ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];

    private static readonly string[] FlatPitchNames =
        ["C", "D♭", "D", "E♭", "E", "F", "G♭", "G", "A♭", "A", "B♭", "B"];

    /// <summary>降号偏好调（按关系大调主音）：Db(1), Eb(3), F(5), Ab(8), Bb(10)。</summary>
    private static readonly bool[] RelativeMajorPrefersFlats =
        [false, true, false, true, false, true, false, false, true, false, true, false];

    private static readonly Dictionary<string, (int ModeStart, string CanonicalMode)> ModeTable = new(StringComparer.OrdinalIgnoreCase)
    {
        ["major"] = (0, "major"),
        ["maj"] = (0, "major"),
        ["ionian"] = (0, "major"),
        ["dorian"] = (2, "dorian"),
        ["phrygian"] = (4, "phrygian"),
        ["phrygian_dominant"] = (4, "phrygian_dominant"),
        ["phrygian dominant"] = (4, "phrygian_dominant"),
        ["lydian"] = (5, "lydian"),
        ["mixolydian"] = (7, "mixolydian"),
        ["minor"] = (9, "minor"),
        ["min"] = (9, "minor"),
        ["aeolian"] = (9, "minor"),
        ["harmonic_minor"] = (9, "harmonic_minor"),
        ["harmonic minor"] = (9, "harmonic_minor"),
        ["locrian"] = (11, "locrian")
    };

    /// <summary>12 个常用大调与 12 个常用小调选项（供手动调性校准浮层选择）。</summary>
    public static IReadOnlyList<(string KeyValue, string DisplayLabel)> ManualKeyOptions { get; } = BuildManualKeyOptions();

    private static IReadOnlyList<(string KeyValue, string DisplayLabel)> BuildManualKeyOptions()
    {
        var list = new List<(string, string)>(24);
        for (var pc = 0; pc < 12; pc++)
        {
            var majAscii = CanonicalMajorAsciiNames[pc];
            var majPretty = CanonicalMajorNames[pc];
            var relMinorPc = (pc + 9) % 12;
            var relMinorPretty = FormatAsciiNotePretty(CanonicalMinorAsciiNames[relMinorPc]);
            list.Add(($"{majAscii}:major", $"{majPretty} Major（关系小调 {relMinorPretty}m）"));
        }

        for (var pc = 0; pc < 12; pc++)
        {
            var minAscii = CanonicalMinorAsciiNames[pc];
            var minPretty = FormatAsciiNotePretty(minAscii);
            var relMajPc = (pc + 3) % 12;
            var relMajPretty = CanonicalMajorNames[relMajPc];
            list.Add(($"{minAscii}:minor", $"{minPretty} Minor（按 {relMajPretty} 大调记级）"));
        }

        return list;
    }

    /// <summary>尝试解析音名（支持 C/C#/Db/D♭/F♯ 等）到 0..11 半音级。</summary>
    public static bool TryParseNotePitchClass(ReadOnlySpan<char> text, out int pitchClass)
    {
        pitchClass = -1;
        text = text.Trim();
        if (text.IsEmpty)
        {
            return false;
        }

        var basePc = char.ToUpperInvariant(text[0]) switch
        {
            'C' => 0,
            'D' => 2,
            'E' => 4,
            'F' => 5,
            'G' => 7,
            'A' => 9,
            'B' => 11,
            _ => -1
        };
        if (basePc < 0)
        {
            return false;
        }

        var offset = 0;
        for (var i = 1; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '#':
                case '♯':
                    offset++;
                    break;
                case 'b':
                case '♭':
                    offset--;
                    break;
                default:
                    return false;
            }
        }

        pitchClass = ((basePc + offset) % 12 + 12) % 12;
        return true;
    }

    /// <summary>解析调性字符串（如 "E:major"、"C#:minor"、"Eb:dorian"、"Am"、"F#m"）。</summary>
    public static ParsedKey? TryParse(string? keyText)
    {
        if (string.IsNullOrWhiteSpace(keyText))
        {
            return null;
        }

        var trimmed = keyText.Trim();
        string notePart;
        string modePart;

        var colon = trimmed.IndexOf(':');
        if (colon >= 0)
        {
            notePart = trimmed[..colon].Trim();
            modePart = trimmed[(colon + 1)..].Trim();
            if (string.IsNullOrEmpty(modePart))
            {
                modePart = "major";
            }
        }
        else
        {
            var space = trimmed.IndexOf(' ');
            if (space > 0)
            {
                notePart = trimmed[..space].Trim();
                modePart = trimmed[(space + 1)..].Trim();
            }
            else if (trimmed.Length >= 2 && (trimmed[^1] == 'm' || trimmed[^1] == 'M'))
            {
                notePart = trimmed[..^1];
                modePart = trimmed[^1] == 'm' ? "minor" : "major";
            }
            else
            {
                notePart = trimmed;
                modePart = "major";
            }
        }

        if (!TryParseNotePitchClass(notePart, out var rootPc))
        {
            return null;
        }

        if (!ModeTable.TryGetValue(modePart, out var modeInfo))
        {
            return null;
        }

        var (modeStart, canonicalMode) = modeInfo;
        var relativeMajorPc = ((rootPc - modeStart) % 12 + 12) % 12;
        var prefersFlats = RelativeMajorPrefersFlats[relativeMajorPc];
        var canonicalRoot = canonicalMode is "minor" or "harmonic_minor"
            ? CanonicalMinorAsciiNames[rootPc]
            : canonicalMode == "major"
                ? CanonicalMajorAsciiNames[rootPc]
                : (prefersFlats ? FlatPitchNames[rootPc].Replace('♭', 'b') : SharpPitchNames[rootPc]);

        return new ParsedKey(
            rootPc,
            canonicalMode,
            relativeMajorPc,
            prefersFlats,
            $"{canonicalRoot}:{canonicalMode}");
    }

    /// <summary>按给定调性的升降号偏好格式化音名（采用易读符号 ♭ 与 #）。</summary>
    public static string FormatPitchClass(int pitchClass, bool preferFlats)
    {
        var pc = ((pitchClass % 12) + 12) % 12;
        return preferFlats ? FlatPitchNames[pc] : SharpPitchNames[pc];
    }

    /// <summary>把 ASCII 音名（如 "Eb"、"F#"）格式化为统一展示样式（"E♭"、"F#"）。</summary>
    public static string FormatAsciiNotePretty(string? noteName)
    {
        if (string.IsNullOrWhiteSpace(noteName))
        {
            return string.Empty;
        }

        var span = noteName.Trim();
        if (span.Length == 0)
        {
            return string.Empty;
        }

        var head = char.ToUpperInvariant(span[0]);
        if (span.Length == 1)
        {
            return head.ToString();
        }

        var tail = span[1..].Replace('b', '♭').Replace('♯', '#');
        return head + tail;
    }

    /// <summary>格式化调性徽标文案：大调显示 "E♭ Major"，小调或其它调式同时标注关系大调基准。</summary>
    public static string FormatDisplayLabel(ParsedKey? key, bool includeRelativeMajorHint = true)
    {
        if (key is null)
        {
            return "未知调性";
        }

        var rootName = key.IsMajor
            ? CanonicalMajorNames[key.RootPitchClass]
            : key.Mode is "minor" or "harmonic_minor"
                ? FormatAsciiNotePretty(CanonicalMinorAsciiNames[key.RootPitchClass])
                : FormatPitchClass(key.RootPitchClass, key.PrefersFlats);

        var modeTitle = key.Mode switch
        {
            "major" => "Major",
            "minor" => "Minor",
            "harmonic_minor" => "Harm. Minor",
            "dorian" => "Dorian",
            "phrygian" => "Phrygian",
            "phrygian_dominant" => "Phrygian Dom.",
            "lydian" => "Lydian",
            "mixolydian" => "Mixolydian",
            "locrian" => "Locrian",
            _ => key.Mode
        };

        if (!includeRelativeMajorHint || key.IsMajor)
        {
            return $"{rootName} {modeTitle}";
        }

        var relMajName = CanonicalMajorNames[key.RelativeMajorPitchClass];
        return $"{rootName} {modeTitle} ({relMajName} 基准)";
    }

    /// <summary>短标签，用于时间轴转调竖标（如 "E Maj (+1)"、"C#m (+2)"）。</summary>
    public static string FormatModulationBadge(ParsedKey previousKey, ParsedKey nextKey)
    {
        var delta = ComputeSignedSemitoneDelta(previousKey.RelativeMajorPitchClass, nextKey.RelativeMajorPitchClass);
        var shortName = FormatShortKeyName(nextKey);
        if (delta == 0)
        {
            return shortName;
        }

        var sign = delta > 0 ? "+" : string.Empty;
        return $"{shortName} ({sign}{delta})";
    }

    public static string FormatShortKeyName(ParsedKey key)
    {
        if (key.IsMajor)
        {
            return $"{CanonicalMajorNames[key.RootPitchClass]} Maj";
        }

        if (key.IsMinor)
        {
            return $"{FormatAsciiNotePretty(CanonicalMinorAsciiNames[key.RootPitchClass])}m";
        }

        if (key.Mode == "harmonic_minor")
        {
            return $"{FormatAsciiNotePretty(CanonicalMinorAsciiNames[key.RootPitchClass])}m (Harm)";
        }

        if (key.Mode == "phrygian_dominant")
        {
            return $"{FormatPitchClass(key.RootPitchClass, key.PrefersFlats)} Phryg.Dom";
        }

        var root = FormatPitchClass(key.RootPitchClass, key.PrefersFlats);
        return $"{root} {char.ToUpperInvariant(key.Mode[0])}{key.Mode[1..]}";
    }

    /// <summary>计算从前调到后调的有符号最小半音差（范围 [-5, +6]）。</summary>
    public static int ComputeSignedSemitoneDelta(int fromPitchClass, int toPitchClass)
    {
        var diff = ((toPitchClass - fromPitchClass) % 12 + 12) % 12;
        return diff > 6 ? diff - 12 : diff;
    }
}
