using System.Threading;
using System.Windows;
using System.Windows.Media;
using EchoGarage.Core.Models;

namespace EchoGarage.App.Services;

/// <summary>
/// Swaps the first merged resource dictionary (the theme) at runtime. Controls and views
/// reference theme tokens with DynamicResource so switching does not require a restart.
/// </summary>
public static class ThemeManager
{
    private static readonly Dictionary<ThemeKind, Uri> ThemeUris = new()
    {
        [ThemeKind.PureStudio] = new(
            "pack://application:,,,/EchoGarage;component/Resources/Themes/PureStudioTheme.xaml", UriKind.Absolute),
        [ThemeKind.WarmPaper] = new(
            "pack://application:,,,/EchoGarage;component/Resources/Themes/WarmPaperTheme.xaml", UriKind.Absolute),
        [ThemeKind.NordicIce] = new(
            "pack://application:,,,/EchoGarage;component/Resources/Themes/NordicIceTheme.xaml", UriKind.Absolute),
        [ThemeKind.MidnightVinyl] = new(
            "pack://application:,,,/EchoGarage;component/Resources/Themes/MidnightVinylTheme.xaml", UriKind.Absolute),
        [ThemeKind.SlateStudio] = new(
            "pack://application:,,,/EchoGarage;component/Resources/Themes/SlateStudioTheme.xaml", UriKind.Absolute)
    };

    private static int _accentColorArgb = unchecked((int)0xFF2563EBu);

    public static ThemeKind Current { get; private set; } = ThemeKind.PureStudio;

    public static bool IsDark => ThemeCatalog.IsDark(Current);

    /// <summary>
    /// 当前主题的强调色。在 UI 线程应用主题时缓存为值语义的 ARGB，后台线程（如封面取色）
    /// 读取时不触碰 WPF 资源字典或画刷，彻底避免跨线程异常。
    /// </summary>
    public static Color AccentColor
    {
        get
        {
            var argb = unchecked((uint)Volatile.Read(ref _accentColorArgb));
            return Color.FromArgb(
                (byte)(argb >> 24),
                (byte)(argb >> 16),
                (byte)(argb >> 8),
                (byte)argb);
        }
    }

    public static event EventHandler<ThemeKind>? ThemeApplied;

    public static void Apply(ThemeKind theme)
    {
        var application = Application.Current;
        if (application is null)
        {
            Current = theme;
            return;
        }

        var dictionaries = application.Resources.MergedDictionaries;
        var dictionary = new ResourceDictionary
        {
            Source = ThemeUris[theme]
        };

        foreach (var value in dictionary.Values)
        {
            if (value is Freezable { CanFreeze: true, IsFrozen: false } freezable)
            {
                freezable.Freeze();
            }
        }

        if (dictionary["AccentBrush"] is SolidColorBrush accentBrush)
        {
            var color = accentBrush.Color;
            var argb = ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
            Volatile.Write(ref _accentColorArgb, unchecked((int)argb));
        }

        if (dictionaries.Count > 0)
        {
            dictionaries[0] = dictionary;
        }
        else
        {
            dictionaries.Add(dictionary);
        }

        Current = theme;
        ThemeApplied?.Invoke(null, theme);
    }
}
