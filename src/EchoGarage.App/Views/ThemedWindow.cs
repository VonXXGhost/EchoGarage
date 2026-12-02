using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using EchoGarage.App.Services;

namespace EchoGarage.App.Views;

/// <summary>Dialog base that follows the current app theme for the native title bar.</summary>
public class ThemedWindow : Window
{
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyTitleBarTheme();
        ClampToWorkArea();
        ThemeManager.ThemeApplied += OnThemeApplied;
        Loaded += OnLoadedClampToWorkArea;
        Closed += OnClosed;
    }

    private void OnThemeApplied(object? sender, Core.Models.ThemeKind theme) => ApplyTitleBarTheme();

    private void OnLoadedClampToWorkArea(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoadedClampToWorkArea;
        var workArea = SystemParameters.WorkArea;
        if (ActualWidth > 0 && !double.IsNaN(Left))
        {
            var maxLeft = Math.Max(workArea.Left, workArea.Right - ActualWidth);
            if (Left < workArea.Left || Left > maxLeft)
            {
                Left = Math.Clamp(Left, workArea.Left, maxLeft);
            }
        }

        if (ActualHeight > 0 && !double.IsNaN(Top))
        {
            var maxTop = Math.Max(workArea.Top, workArea.Bottom - ActualHeight);
            if (Top < workArea.Top || Top > maxTop)
            {
                Top = Math.Clamp(Top, workArea.Top, maxTop);
            }
        }
    }

    private void ClampToWorkArea()
    {
        var workArea = SystemParameters.WorkArea;
        var maxW = Math.Max(double.IsNaN(MinWidth) ? 0 : MinWidth, Math.Max(360, workArea.Width - 32));
        var maxH = Math.Max(double.IsNaN(MinHeight) ? 0 : MinHeight, Math.Max(320, workArea.Height - 32));
        MaxWidth = Math.Min(MaxWidth, maxW);
        MaxHeight = Math.Min(MaxHeight, maxH);

        if (!double.IsNaN(Width) && Width > MaxWidth)
        {
            Width = MaxWidth;
        }

        if (!double.IsNaN(Height) && Height > MaxHeight)
        {
            Height = MaxHeight;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        ThemeManager.ThemeApplied -= OnThemeApplied;
        Loaded -= OnLoadedClampToWorkArea;
        Closed -= OnClosed;
    }

    private void ApplyTitleBarTheme()
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            var enabled = ThemeManager.IsDark ? 1 : 0;
            if (DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
            }
        }
        catch
        {
            // Older builds keep the default title bar.
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
