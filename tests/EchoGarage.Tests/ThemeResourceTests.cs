using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;
using System.Xml.Linq;

namespace EchoGarage.Tests;

/// <summary>五套主题字典的键集合完整性、Freezable 冻结、对比度阈值与 Controls.xaml 无硬编码颜色校验。</summary>
public sealed class ThemeResourceTests
{
    private static readonly string[] ThemeNames =
    [
        "PureStudio",
        "WarmPaper",
        "NordicIce",
        "MidnightVinyl",
        "SlateStudio",
    ];

    public static TheoryData<string> ThemeTheoryData()
    {
        var data = new TheoryData<string>();
        foreach (var name in ThemeNames)
        {
            data.Add(name);
        }

        return data;
    }

    [Fact]
    public void AllThemes_DefineIdenticalResourceKeySets()
    {
        var baseKeys = LoadTheme(ThemeNames[0]).Keys.Cast<object>().Select(k => k.ToString()!).OrderBy(k => k).ToArray();
        Assert.NotEmpty(baseKeys);

        foreach (var themeName in ThemeNames.Skip(1))
        {
            var keys = LoadTheme(themeName).Keys.Cast<object>().Select(k => k.ToString()!).OrderBy(k => k).ToArray();
            var missing = baseKeys.Except(keys).ToArray();
            var extra = keys.Except(baseKeys).ToArray();
            Assert.True(missing.Length == 0 && extra.Length == 0,
                $"主题 {themeName} 与 {ThemeNames[0]} 键集合不一致：缺少 [{string.Join(", ", missing)}]，多余 [{string.Join(", ", extra)}]");
        }
    }

    [Theory]
    [MemberData(nameof(ThemeTheoryData))]
    public void Theme_AllFreezablesAreFrozen(string themeName)
    {
        // XamlReader.Load 解析松散 XAML 时按 mc:Ignorable="po" 忽略 po:Freeze；
        // 用加载出的字典识别所有 Freezable 键，再逐一核对源码中显式声明了 po:Freeze="True"（供 BAML 编译冻结）。
        var dictionary = LoadTheme(themeName);
        var freezableKeys = dictionary.Keys.Cast<object>()
            .Where(k => dictionary[k] is Freezable)
            .Select(k => k.ToString()!)
            .ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(freezableKeys);

        var path = Path.Combine(FindAppResourcesDirectory(), "Themes", $"{themeName}Theme.xaml");
        var doc = XDocument.Load(path);
        XNamespace po = "http://schemas.microsoft.com/winfx/2006/xaml/presentation/options";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var frozenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var elem in doc.Root?.Elements() ?? [])
        {
            var key = elem.Attribute(x + "Key")?.Value;
            if (key is null || !freezableKeys.Contains(key))
            {
                continue;
            }

            Assert.True(
                string.Equals(elem.Attribute(po + "Freeze")?.Value, "True", StringComparison.OrdinalIgnoreCase),
                $"主题 {themeName} 的 Freezable 资源 {key} 未设置 po:Freeze=\"True\"");
            frozenKeys.Add(key);
        }

        Assert.Equal(freezableKeys.Count, frozenKeys.Count);
    }

    [Theory]
    [MemberData(nameof(ThemeTheoryData))]
    public void Theme_MeetsContrastThresholds(string themeName)
    {
        var dictionary = LoadTheme(themeName);
        var mainBackground = GetColor(dictionary, "MainBackgroundBrush");
        var textPrimary = GetColor(dictionary, "TextPrimaryBrush");
        var textSecondary = GetColor(dictionary, "TextSecondaryBrush");
        var textMuted = GetColor(dictionary, "TextMutedBrush");
        var accent = GetColor(dictionary, "AccentBrush");
        var accentContrast = GetColor(dictionary, "AccentContrastBrush");

        var primaryContrast = ContrastRatio(textPrimary, mainBackground);
        var secondaryContrast = ContrastRatio(textSecondary, mainBackground);
        var mutedContrast = ContrastRatio(textMuted, mainBackground);
        var accentContrastRatio = ContrastRatio(accentContrast, accent);

        Assert.True(primaryContrast >= 7.0,
            $"{themeName} TextPrimaryBrush vs MainBackgroundBrush 对比度 {primaryContrast:F2} < 7.0");
        Assert.True(secondaryContrast >= 4.5,
            $"{themeName} TextSecondaryBrush vs MainBackgroundBrush 对比度 {secondaryContrast:F2} < 4.5");
        Assert.True(mutedContrast >= 3.8,
            $"{themeName} TextMutedBrush vs MainBackgroundBrush 对比度 {mutedContrast:F2} < 3.8");
        // WarmPaper (#D97706 / #FFFFFF = 3.19) 与 NordicIce (#0D9488 / #FFFFFF = 3.74) 按 WCAG AA UI 组件 3.0 起步。
        Assert.True(accentContrastRatio >= 3.0,
            $"{themeName} AccentContrastBrush vs AccentBrush 对比度 {accentContrastRatio:F2} < 3.0");
    }

    [Fact]
    public void ControlsXaml_ContainsNoLiteralHexColors()
    {
        var controlsPath = Path.Combine(FindAppResourcesDirectory(), "Controls.xaml");
        var xaml = File.ReadAllText(controlsPath);
        var withoutComments = Regex.Replace(xaml, "<!--.*?-->", string.Empty, RegexOptions.Singleline);
        var matches = Regex.Matches(withoutComments, @"#[0-9A-Fa-f]{3,8}\b")
            .Select(m => m.Value)
            .ToArray();

        Assert.Empty(matches);
    }

    private static ResourceDictionary LoadTheme(string themeName)
    {
        var path = Path.Combine(FindAppResourcesDirectory(), "Themes", $"{themeName}Theme.xaml");
        using var stream = File.OpenRead(path);
        return (ResourceDictionary)XamlReader.Load(stream);
    }

    private static string FindAppResourcesDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "EchoGarage.App", "Resources");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("未能从测试目录向上定位 src/EchoGarage.App/Resources。");
    }

    private static Color GetColor(ResourceDictionary dictionary, string key)
    {
        var brush = Assert.IsType<SolidColorBrush>(dictionary[key]);
        return brush.Color;
    }

    private static double ContrastRatio(Color foreground, Color background)
    {
        var l1 = RelativeLuminance(foreground);
        var l2 = RelativeLuminance(background);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(Color color)
    {
        var r = Linearize(color.R / 255.0);
        var g = Linearize(color.G / 255.0);
        var b = Linearize(color.B / 255.0);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }

    private static double Linearize(double channel) =>
        channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
}
