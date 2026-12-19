using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using EchoGarage.App.Services;

namespace EchoGarage.App.Views;

/// <summary>Dialog base that follows the current app theme for the native title bar.</summary>
public class ThemedWindow : Window
{
    private const uint MonitorDefaultToNearest = 2;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyTitleBarTheme();
        ClampToWorkArea();
        ThemeManager.ThemeApplied += OnThemeApplied;
        Loaded += OnLoadedClampToWorkArea;
        Closed += OnClosed;
    }

    /// <summary>
    /// 返回窗口所在显示器（多屏场景优先依据窗口句柄或 Owner 句柄）的工作区（DIP）。
    /// Win32 查询失败时回退到主屏 <see cref="SystemParameters.WorkArea"/>。
    /// </summary>
    internal static Rect GetWorkAreaForWindow(Window window)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            Visual dpiVisual = window;

            // 子窗口刚初始化且按 CenterOwner 定位时，可能还未移动到 Owner 所在显示器；
            // 优先取 Owner 所在显示器工作区，避免副屏对话框被主屏尺寸误裁切。
            if (!window.IsLoaded &&
                window.Owner is { } owner &&
                window.WindowStartupLocation == WindowStartupLocation.CenterOwner)
            {
                var ownerHandle = new WindowInteropHelper(owner).Handle;
                if (ownerHandle != IntPtr.Zero)
                {
                    handle = ownerHandle;
                    dpiVisual = owner;
                }
            }
            else if (handle == IntPtr.Zero && window.Owner is { } fallbackOwner)
            {
                handle = new WindowInteropHelper(fallbackOwner).Handle;
                dpiVisual = fallbackOwner;
            }

            if (handle != IntPtr.Zero)
            {
                var monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);
                if (TryGetMonitorWorkAreaDip(monitor, dpiVisual, out var workArea))
                {
                    return workArea;
                }
            }
        }
        catch
        {
            // Fall back to primary monitor work area below.
        }

        return SystemParameters.WorkArea;
    }

    /// <summary>
    /// 根据 DIP 坐标矩形查询最近显示器的工作区（DIP），用于窗口尚未创建 HWND 时恢复多屏位置。
    /// </summary>
    internal static Rect GetWorkAreaForRect(Rect dipRect, Visual? visual)
    {
        try
        {
            var (scaleX, scaleY) = GetDpiScale(visual);
            var physicalRect = new RECT
            {
                Left = (int)Math.Floor(dipRect.Left * scaleX),
                Top = (int)Math.Floor(dipRect.Top * scaleY),
                Right = (int)Math.Ceiling(dipRect.Right * scaleX),
                Bottom = (int)Math.Ceiling(dipRect.Bottom * scaleY)
            };

            var monitor = MonitorFromRect(ref physicalRect, MonitorDefaultToNearest);
            if (TryGetMonitorWorkAreaDip(monitor, visual, out var workArea))
            {
                return workArea;
            }
        }
        catch
        {
            // Fall back to primary monitor work area below.
        }

        return SystemParameters.WorkArea;
    }

    private static bool TryGetMonitorWorkAreaDip(IntPtr monitor, Visual? visual, out Rect workArea)
    {
        workArea = default;
        if (monitor == IntPtr.Zero)
        {
            return false;
        }

        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info))
        {
            return false;
        }

        // 混合 DPI 多屏场景优先查询目标显示器自身的有效 DPI，避免拿旧屏的 VisualTreeHelper.GetDpi 误算工作区。
        var (scaleX, scaleY) = TryGetMonitorDpiScale(monitor) ?? GetDpiScale(visual);
        var width = (info.rcWork.Right - info.rcWork.Left) / scaleX;
        var height = (info.rcWork.Bottom - info.rcWork.Top) / scaleY;
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        workArea = new Rect(
            info.rcWork.Left / scaleX,
            info.rcWork.Top / scaleY,
            width,
            height);
        return true;
    }

    private static (double ScaleX, double ScaleY)? TryGetMonitorDpiScale(IntPtr monitor)
    {
        try
        {
            const int mdtEffectiveDpi = 0;
            if (GetDpiForMonitor(monitor, mdtEffectiveDpi, out var dpiX, out var dpiY) == 0 &&
                dpiX > 0 && dpiY > 0)
            {
                return (dpiX / 96.0, dpiY / 96.0);
            }
        }
        catch
        {
            // Fall back to visual DPI on older platforms.
        }

        return null;
    }

    private static (double ScaleX, double ScaleY) GetDpiScale(Visual? visual)
    {
        if (visual is not null)
        {
            var dpi = VisualTreeHelper.GetDpi(visual);
            if (dpi.DpiScaleX > 0 && dpi.DpiScaleY > 0)
            {
                return (dpi.DpiScaleX, dpi.DpiScaleY);
            }
        }

        return (1.0, 1.0);
    }

    private void OnThemeApplied(object? sender, Core.Models.ThemeKind theme) => ApplyTitleBarTheme();

    private void OnLoadedClampToWorkArea(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoadedClampToWorkArea;
        var workArea = GetWorkAreaForWindow(this);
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
        var workArea = GetWorkAreaForWindow(this);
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

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect([In] ref RECT lprc, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
