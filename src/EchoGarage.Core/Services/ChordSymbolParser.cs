using EchoGarage.Core.Models;

namespace EchoGarage.Core.Services;

/// <summary>
/// 解析 Harte / SheetSage2 和弦记号（如 <c>F:maj7</c>、<c>G:maj/3</c>、<c>F#:hdim7</c>、<c>C:sus4(b7)</c>）
/// 以及常见流行简写（如 <c>Am7</c>、<c>G/B</c>、<c>F#m7b5</c>）为结构化 <see cref="ParsedChord"/>。
/// </summary>
public static class ChordSymbolParser
{
    private static readonly Dictionary<string, int> HarteIntervals = new(StringComparer.OrdinalIgnoreCase)
    {
        ["1"] = 0,
        ["b2"] = 1,
        ["2"] = 2,
        ["#2"] = 3,
        ["b3"] = 3,
        ["3"] = 4,
        ["4"] = 5,
        ["#4"] = 6,
        ["b5"] = 6,
        ["5"] = 7,
        ["#5"] = 8,
        ["b6"] = 8,
        ["6"] = 9,
        ["bb7"] = 9,
        ["b7"] = 10,
        ["7"] = 11,
        ["b9"] = 1,
        ["9"] = 2,
        ["#9"] = 3,
        ["11"] = 5,
        ["#11"] = 6,
        ["b13"] = 8,
        ["13"] = 9
    };

    public static ParsedChord Parse(string? symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol))
        {
            return ParsedChord.NoChord;
        }

        var text = symbol.Trim();
        if (text.Equals("N", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("X", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("N.C.", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("NC", StringComparison.OrdinalIgnoreCase) ||
            text == "—")
        {
            return ParsedChord.NoChord;
        }

        // 先拆斜杠低音（注意避开 "6/9" 中的斜杠：6/9 后紧跟单个 '9' 且左侧以 '6' 结尾）。
        string mainPart = text;
        string? slashPart = null;
        var slashIndex = FindBassSlashIndex(text);
        if (slashIndex > 0 && slashIndex < text.Length - 1)
        {
            mainPart = text[..slashIndex].Trim();
            slashPart = text[(slashIndex + 1)..].Trim();
        }

        string rootStr;
        string rawQuality;
        var colonIndex = mainPart.IndexOf(':');
        if (colonIndex > 0)
        {
            rootStr = mainPart[..colonIndex].Trim();
            rawQuality = mainPart[(colonIndex + 1)..].Trim();
            if (string.IsNullOrEmpty(rawQuality))
            {
                rawQuality = "maj";
            }
        }
        else
        {
            // 流行简写格式（如 "F#m7b5"、"Bbmaj7"、"C"）
            if (!TrySplitPopularRoot(mainPart, out rootStr, out var suffix))
            {
                return ParsedChord.NoChord;
            }

            rawQuality = NormalizePopularQuality(suffix);
        }

        if (!ChordKeyHelper.TryParseNotePitchClass(rootStr, out var rootPc))
        {
            return ParsedChord.NoChord;
        }

        int? bassPc = null;
        int? bassInterval = null;
        string? originalBassName = null;
        if (!string.IsNullOrEmpty(slashPart))
        {
            var normalizedSlash = slashPart.Replace('♭', 'b').Replace('♯', '#');
            if (HarteIntervals.TryGetValue(normalizedSlash, out var interval))
            {
                if (interval != 0)
                {
                    bassInterval = interval;
                    bassPc = (rootPc + interval) % 12;
                }
            }
            else if (ChordKeyHelper.TryParseNotePitchClass(normalizedSlash, out var absBassPc))
            {
                if (absBassPc != rootPc)
                {
                    bassPc = absBassPc;
                    bassInterval = ((absBassPc - rootPc) % 12 + 12) % 12;
                    originalBassName = slashPart;
                }
            }
        }

        return new ParsedChord(
            IsNoChord: false,
            RootPitchClass: rootPc,
            RawQuality: CanonicalizeHarteQuality(rawQuality),
            OriginalRootName: rootStr,
            BassPitchClass: bassPc,
            BassIntervalSemitones: bassInterval,
            OriginalBassName: originalBassName);
    }

    private static int FindBassSlashIndex(string text)
    {
        var lastSlash = text.LastIndexOf('/');
        if (lastSlash <= 0)
        {
            return -1;
        }

        // 跳过 6/9 记法（例如 "C6/9" 或 "Am6/9"），若后面还有第二个斜杠则取最后一个。
        if (lastSlash >= 1 && text[lastSlash - 1] == '6' &&
            lastSlash + 1 < text.Length && text[lastSlash + 1] == '9' &&
            lastSlash + 2 == text.Length)
        {
            return -1;
        }

        return lastSlash;
    }

    private static bool TrySplitPopularRoot(string text, out string root, out string suffix)
    {
        root = string.Empty;
        suffix = string.Empty;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var first = char.ToUpperInvariant(text[0]);
        if (first is < 'A' or > 'G')
        {
            return false;
        }

        var len = 1;
        while (len < text.Length && text[len] is '#' or '♯' or 'b' or '♭')
        {
            len++;
        }

        root = text[..len];
        suffix = text[len..];
        return true;
    }

    private static string NormalizePopularQuality(string suffix)
    {
        if (string.IsNullOrEmpty(suffix))
        {
            return "maj";
        }

        var s = suffix.Replace('♭', 'b').Replace('♯', '#').Replace("Δ", "maj");
        return s switch
        {
            "M" or "maj" => "maj",
            "m" or "-" or "min" => "min",
            "M7" or "maj7" => "maj7",
            "m7" or "-7" or "min7" => "min7",
            "7" => "7",
            "m7b5" or "m7-5" or "ø" or "ø7" or "hdim7" => "hdim7",
            "dim7" or "°7" or "o7" => "dim7",
            "dim" or "°" or "o" => "dim",
            "aug" or "+" => "aug",
            "sus4" or "sus" => "sus4",
            "sus2" => "sus2",
            "7sus4" or "sus4(b7)" => "sus4(b7)",
            "9sus4" or "sus4(b7,9)" => "sus4(b7,9)",
            "mM7" or "m(maj7)" or "minmaj7" => "minmaj7",
            "6" or "maj6" => "maj6",
            "m6" or "min6" => "min6",
            "6/9" or "maj6(9)" => "maj6(9)",
            "m6/9" or "min6(9)" => "min6(9)",
            "add9" or "maj(9)" => "maj(9)",
            "madd9" or "min(9)" => "min(9)",
            "9" => "9",
            "maj9" or "M9" => "maj9",
            "m9" or "min9" => "min9",
            "7b9" or "7(b9)" => "7(b9)",
            "7#9" or "7(#9)" => "7(#9)",
            "11" => "11",
            "m11" or "min11" => "min11",
            "13" => "13",
            "maj13" or "M13" => "maj13",
            "m13" or "min13" => "min13",
            _ => s
        };
    }

    private static string CanonicalizeHarteQuality(string raw)
    {
        var q = raw.Trim().Replace('♭', 'b').Replace('♯', '#');
        return q switch
        {
            "" or "maj" => "maj",
            "min" => "min",
            "7" => "7",
            "maj7" => "maj7",
            "min7" => "min7",
            "minmaj7" => "minmaj7",
            "hdim7" => "hdim7",
            "dim7" => "dim7",
            "dim" => "dim",
            "aug" => "aug",
            "sus4" => "sus4",
            "sus2" => "sus2",
            "sus4(b7)" or "7sus4" => "sus4(b7)",
            "sus4(b7,9)" or "9sus4" => "sus4(b7,9)",
            "maj6" or "6" => "maj6",
            "min6" => "min6",
            "maj6(9)" => "maj6(9)",
            "min6(9)" => "min6(9)",
            "maj(9)" => "maj(9)",
            "min(9)" => "min(9)",
            "maj(11)" => "maj(11)",
            "min(11)" => "min(11)",
            "9" => "9",
            "maj9" => "maj9",
            "min9" => "min9",
            "7(b9)" => "7(b9)",
            "7(#9)" => "7(#9)",
            "11" => "11",
            "maj9(11)" => "maj9(11)",
            "min11" => "min11",
            "13" => "13",
            "maj13" => "maj13",
            "min13" => "min13",
            _ => q
        };
    }
}
