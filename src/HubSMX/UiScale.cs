using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace HubSMX;

/// <summary>
/// 统一界面比例：以 2K（2560×1400 / 2560×1440）屏幕为基准，窗口宽度始终约占屏幕宽度的 18%，
/// 避免 4K 屏或 Win+P 切换显示器后整窗被系统 DPI 放大成“变宽变肥”。
/// </summary>
internal static class UiScale
{
    public const double RefWidth = 2560.0;
    public const double RefHeight = 1400.0;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    public static bool TryGetPrimaryMonitor(out RECT work, out RECT bounds, out double osScale)
    {
        work = default;
        bounds = default;
        osScale = 1.0;
        try
        {
            // MONITOR_DEFAULTTOPRIMARY：始终跟随当前主显示器（Win+P 切换后以新主屏为准）
            IntPtr mon = MonitorFromWindow(IntPtr.Zero, 1);
            if (mon == IntPtr.Zero) return false;
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(mon, ref mi)) return false;
            if (mi.rcMonitor.Right <= mi.rcMonitor.Left || mi.rcMonitor.Bottom <= mi.rcMonitor.Top) return false;
            bounds = mi.rcMonitor;
            work = mi.rcWork;
            try
            {
                if (GetDpiForMonitor(mon, 0, out uint dx, out uint dy) == 0 && dx >= 96)
                    osScale = dx / 96.0;
            }
            catch { }
            return true;
        }
        catch { return false; }
    }

    /// <summary>按当前主屏分辨率计算应使用的界面像素比例（相对 2K 基准），而非系统 DPI 比例。</summary>
    public static double EffectiveScale()
    {
        if (!TryGetPrimaryMonitor(out _, out RECT b, out _)) return 1.0;
        double w = b.Right - b.Left, h = b.Bottom - b.Top;
        if (w <= 0 || h <= 0) return 1.0;
        // 4K 3840×2400 → 1.5；2K 2560×1400 → 1.0；1080p → 0.75。
        // 取宽/高比例中的较小值，既保持与 2K 相同的横向占屏比例，又保证高度不超出屏幕。
        double s = Math.Min(w / RefWidth, h / RefHeight);
        return Math.Clamp(s, 0.60, 2.5);
    }

    public static double OsScale(IntPtr hwnd)
    {
        try
        {
            // 主面板始终停靠在主屏，比例必须跟随主屏当前的系统 DPI；
            // 不能信任窗口 HWND 的 DPI（Win+P 切屏后隐藏窗口的 HWND 可能还停留在旧 DPI，
            // 会导致 4K 切回 2K 时 k 被算成 0.5，主面板被压成很小一条）。
            if (TryGetPrimaryMonitor(out _, out _, out double primaryScale) && primaryScale >= 0.5)
                return primaryScale;
            if (hwnd != IntPtr.Zero)
            {
                uint d = GetDpiForWindow(hwnd);
                if (d >= 96) return d / 96.0;
            }
        }
        catch { }
        return 1.0;
    }

    /// <summary>把内容按 k = 目标比例 / 系统 DPI 比例 做布局缩放，保持矢量文字清晰。</summary>
    public static void SetLayoutScale(FrameworkElement root, double k)
    {
        if (root == null) return;
        root.LayoutTransform = Math.Abs(k - 1.0) < 0.0005
            ? Transform.Identity
            : new ScaleTransform(k, k);
    }

    /// <summary>为动态高度 WPF 窗口套用与主面板一致的 2K 基准比例。</summary>
    public static double ApplyWindow(Window win, FrameworkElement root, double designWidth, double? designHeight = null)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(win).Handle;
            double os = OsScale(hwnd);
            double target = EffectiveScale();
            double k = Math.Clamp(target / Math.Max(0.5, os), 0.35, 1.5);
            if (root != null) SetLayoutScale(root, k);
            win.Width = designWidth * k;
            if (designHeight.HasValue) win.Height = designHeight.Value * k;
            return k;
        }
        catch { return 1.0; }
    }
}
