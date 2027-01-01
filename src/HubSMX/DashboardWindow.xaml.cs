using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace HubSMX;

/// <summary>
/// 全屏悬浮数据看板：无边框、置顶、不抢焦点、固定贴顶居中，透明度独立设置。
/// 同时接入 PresentMon 的 FPS / 1% Low，游戏（无边框全屏或窗口化）中可实时查看。
/// </summary>
public partial class DashboardWindow : Window
{
    private readonly FanService _svc;
    private readonly FpsService _fps;
    private readonly AppConfig _cfg;
    private readonly Action _disable;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _dispTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private int _dispPasses;
    private bool _shown;
    private ClickOutsideDismiss _dashMenuDismiss;

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const double DashHeightDip = 36.0;
    private double _dashWidthDip = 715.0;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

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

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private double _dashLayoutScale = double.NaN;
    private bool _dashPositioning;

    private Rect GetPrimaryWorkAreaDip()
    {
        try
        {
            IntPtr mon = MonitorFromWindow(IntPtr.Zero, 1);
            if (mon != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(mon, ref mi) &&
                    mi.rcWork.Right > mi.rcWork.Left && mi.rcWork.Bottom > mi.rcWork.Top)
                {
                    // 用主屏自己的 DPI 换算，不依赖悬浮窗当前所在屏幕的 DPI（Win+P 切换后可能滞后）
                    double scale = 1.0;
                    try
                    {
                        if (GetDpiForMonitor(mon, 0, out uint dx, out uint dy) == 0 && dx >= 96)
                            scale = dx / 96.0;
                    }
                    catch { }
                    return new Rect(
                        mi.rcWork.Left / scale, mi.rcWork.Top / scale,
                        (mi.rcWork.Right - mi.rcWork.Left) / scale,
                        (mi.rcWork.Bottom - mi.rcWork.Top) / scale);
                }
            }
        }
        catch { }
        return SystemParameters.WorkArea;
    }

    private void ScheduleDisplayRefresh(int passes)
    {
        try
        {
            _dispPasses = Math.Max(1, passes);
            _dispTimer.Stop();
            _dispTimer.Start();
        }
        catch { }
    }

    private void OnDisplaySettingsChanged(object sender, EventArgs e)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { if (_shown) PositionFromConfig(); } catch { }
                ScheduleDisplayRefresh(3);
            }), DispatcherPriority.Loaded);
        }
        catch { }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { if (_shown) PositionFromConfig(); } catch { }
                ScheduleDisplayRefresh(4);
            }), DispatcherPriority.Loaded);
        }
        catch { }
    }

    public DashboardWindow(FanService svc, FpsService fps, AppConfig cfg, Action save, Action disable)
    {
        _svc = svc;
        _fps = fps;
        _cfg = cfg;
        _disable = disable;
        InitializeComponent();
        _clockTimer.Tick += (_, __) => UpdateClock();
        RefreshContentLayout();

        SizeChanged += (_, __) =>
        {
            try
            {
                if (_shown) PositionFromConfig();
            }
            catch { }
        };

        SourceInitialized += (_, __) =>
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                ex |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
                if (_cfg.DashboardClickThrough) ex |= WS_EX_TRANSPARENT;
                else ex &= ~WS_EX_TRANSPARENT;
                SetWindowLong(hwnd, GWL_EXSTYLE, ex);
            }
            catch { }
        };

        _timer.Tick += (_, __) => UpdateData();
        _dispTimer.Tick += (_, __) =>
        {
            try
            {
                if (_shown) PositionFromConfig();
                if (--_dispPasses <= 0) _dispTimer.Stop();
            }
            catch { }
        };
        try { SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged; } catch { }
        Closed += (_, __) =>
        {
            try { SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; } catch { }
            try { _dispTimer.Stop(); } catch { }
            try { _clockTimer.Stop(); } catch { }
        };
    }

    public void SetOpacity(double value)
    {
        try { Opacity = Math.Clamp(value, 0.2, 1.0); } catch { }
    }

    public void SetClickThrough(bool on)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            ex = on ? (ex | WS_EX_TRANSPARENT) : (ex & ~WS_EX_TRANSPARENT);
            SetWindowLong(hwnd, GWL_EXSTYLE, ex);
        }
        catch { }
    }

    public void ShowDashboard()
    {
        if (!_shown)
        {
            RefreshContentLayout();
            _shown = true;
            SetOpacity(_cfg.DashboardOpacity);
            // 先按内容测量宽度，再决定默认位置
            Show();
            SetClickThrough(_cfg.DashboardClickThrough);
            UpdateLayout();
            PositionFromConfig();
            _timer.Start();
            UpdateClock();
            _clockTimer.Start();
            UpdateData();
        }
        else
        {
            RefreshContentLayout();
            if (!IsVisible) Show();
            SetOpacity(_cfg.DashboardOpacity);
            SetClickThrough(_cfg.DashboardClickThrough);
            _timer.Start();
            UpdateClock();
            _clockTimer.Start();
            UpdateData();
        }
    }

    public void HideDashboard()
    {
        _shown = false;
        CloseDashMenu();
        try { _timer.Stop(); } catch { }
        try { _clockTimer.Stop(); } catch { }
        try { if (IsVisible) Hide(); } catch { }
    }

    public void CloseForExit()
    {
        _shown = false;
        CloseDashMenu();
        try { _timer.Stop(); } catch { }
        try { _clockTimer.Stop(); } catch { }
        try { Close(); } catch { }
    }

    /// <summary>顶栏看板内容开关变化时，重新分配各模块与分隔线并收紧/居中窗口。</summary>
    public void RefreshContentLayout()
    {
        try
        {
            bool memOn = DashboardItems.IsOn(_cfg, "memory");
            bool vramOn = DashboardItems.IsOn(_cfg, "vram");
            MemRow.Visibility = memOn ? Visibility.Visible : Visibility.Collapsed;
            VramRow.Visibility = vramOn ? Visibility.Visible : Visibility.Collapsed;

            var groups = new (FrameworkElement Group, double Width, FrameworkElement SepBefore, bool On)[]
            {
                (FpsGroup, 72, null, DashboardItems.IsOn(_cfg, "fps")),
                (CpuGpuGroup, 150, SepFps, DashboardItems.IsOn(_cfg, "cpu_gpu")),
                (MemoryGroup, 138, SepCpu, memOn || vramOn),
                (DiskGroup, 64, SepMem, DashboardItems.IsOn(_cfg, "disk")),
                (NetGroup, 64, SepDisk, DashboardItems.IsOn(_cfg, "net")),
                (TimeGroup, 76, SepNet, DashboardItems.IsOn(_cfg, "time")),
                (HeartGroup, 62, SepTime, DashboardItems.IsOn(_cfg, "band_hr")),
            };
            double sum = 0;
            int count = 0;
            for (int i = 0; i < groups.Length; i++)
            {
                var e = groups[i];
                e.Group.Visibility = e.On ? Visibility.Visible : Visibility.Collapsed;
                bool showSep = e.On && count > 0;
                if (e.SepBefore != null)
                    e.SepBefore.Visibility = showSep ? Visibility.Visible : Visibility.Collapsed;
                if (e.On)
                {
                    sum += e.Width;
                    count++;
                }
            }
            if (count == 0)
            {
                TxtDashEmpty.Visibility = Visibility.Visible;
                _dashWidthDip = 23 + 160;
            }
            else
            {
                TxtDashEmpty.Visibility = Visibility.Collapsed;
                _dashWidthDip = 23 + sum + 11 * (count - 1);
            }
            _dashLayoutScale = double.NaN;
            if (_shown)
            {
                UpdateLayout();
                PositionFromConfig();
            }
        }
        catch { }
    }

    private void UpdateClock()
    {
        try
        {
            var now = DateTime.Now;
            string text = now.ToString("HH:mm:ss");
            if (!string.Equals(TxtClock.Text, text, StringComparison.Ordinal))
                TxtClock.Text = text;
            TxtClock.ToolTip = now.ToString("yyyy-MM-dd dddd");
            // 每次对齐到下一秒边界，避免固定 1000ms 定时器累计漂移
            int delay = 1000 - now.Millisecond;
            if (delay < 40) delay += 1000;
            _clockTimer.Interval = TimeSpan.FromMilliseconds(delay);
        }
        catch { }
    }

    private void PositionFromConfig()
    {
        if (_dashPositioning) return;
        _dashPositioning = true;
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            if (UiScale.TryGetPrimaryMonitor(out var work, out _, out _))
            {
                double target = UiScale.EffectiveScale();
                double os = UiScale.OsScale(hwnd);
                double k = Math.Clamp(target / Math.Max(0.5, os), 0.35, 1.5);
                if (double.IsNaN(_dashLayoutScale) || Math.Abs(k - _dashLayoutScale) >= 0.0005)
                {
                    _dashLayoutScale = k;
                    UiScale.SetLayoutScale(Root, k);
                    Width = _dashWidthDip * k;
                    Height = DashHeightDip * k;
                }
                // 直接按物理像素定位和定尺寸，避免 Win+P 切换显示器后 WPF/系统 DPI 更新滞后导致悬浮栏被裁切。
                int wPx = Math.Max(1, (int)Math.Round(_dashWidthDip * target));
                int hPx = Math.Max(1, (int)Math.Round(DashHeightDip * target));
                int x = work.Left + Math.Max(0, (work.Right - work.Left - wPx) / 2);
                int y = work.Top;
                SetWindowPos(hwnd, IntPtr.Zero, x, y, wPx, hPx, SWP_NOZORDER | SWP_NOACTIVATE);
                return;
            }
            var wa = GetPrimaryWorkAreaDip();
            double w = ActualWidth > 0 ? ActualWidth : (Root != null && Root.ActualWidth > 0 ? Root.ActualWidth : _dashWidthDip);
            // 固定贴紧屏幕顶部并水平居中，不留空隙，也不允许被拖离顶部
            Left = wa.Left + Math.Max(0, (wa.Width - w) / 2);
            Top = wa.Top;
        }
        catch { }
        finally { _dashPositioning = false; }
    }

    private void DashMenu_Opened(object sender, RoutedEventArgs e)
    {
        try
        {
            _dashMenuDismiss?.Dispose();
            _dashMenuDismiss = new ClickOutsideDismiss(
                () => (PresentationSource.FromVisual(DashMenu) as HwndSource)?.Handle ?? IntPtr.Zero,
                () => { try { if (DashMenu.IsOpen) DashMenu.IsOpen = false; } catch { } });
        }
        catch { }
    }

    private void DashMenu_Closed(object sender, RoutedEventArgs e)
    {
        try { _dashMenuDismiss?.Dispose(); } catch { }
        _dashMenuDismiss = null;
    }

    private void CloseDashMenu()
    {
        try { if (DashMenu != null && DashMenu.IsOpen) DashMenu.IsOpen = false; } catch { }
        try { _dashMenuDismiss?.Dispose(); } catch { }
        _dashMenuDismiss = null;
    }

    private void MenuClose_Click(object sender, RoutedEventArgs e)
    {
        try { _disable(); } catch { }
    }

    private static readonly Brush ValueBrush = Frozen(0xDC, 0xE5, 0xF2);
    private static readonly Brush PowerBrush = Frozen(0xFF, 0xD1, 0x66);

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static string T(double? v) => v.HasValue ? $"{v.Value:0}℃" : "--℃";
    private static string W(double? v) => v.HasValue ? $"{v.Value:0}W" : "--W";

    /// <summary>CPU/GPU 单行：温度、频率灰白，瓦数与任务栏信息条统一为黄色。</summary>
    private static void SetPowerLine(TextBlock target, string temp, string power, string clock)
    {
        target.Inlines.Clear();
        target.Inlines.Add(new Run(temp + " ") { Foreground = ValueBrush });
        target.Inlines.Add(new Run(power + " ") { Foreground = PowerBrush });
        target.Inlines.Add(new Run(clock) { Foreground = ValueBrush });
    }

    public void UpdateData()
    {
        if (!_shown) return;
        try
        {
            var s = _svc.Latest;
            if (s != null && s.Ready)
            {
                if (s.CpuTemp.HasValue || s.CpuPower.HasValue)
                {
                    SetPowerLine(TxtCpu, T(s.CpuTemp), W(s.CpuPower),
                        s.CpuClockMhz.HasValue ? $"{s.CpuClockMhz.Value / 1000.0:0.##}GHz" : "--GHz");
                }
                else SetPowerLine(TxtCpu, "--℃", "--W", "--GHz");

                if (s.GpuTemp.HasValue || s.GpuPower.HasValue || s.GpuClockMhz.HasValue)
                {
                    SetPowerLine(TxtGpu, T(s.GpuTemp), W(s.GpuPower),
                        s.GpuClockMhz.HasValue ? $"{s.GpuClockMhz.Value / 1000.0:0.##}GHz" : "--GHz");
                }
                else SetPowerLine(TxtGpu, "--℃", "--W", "--GHz");

                if (s.MemUsedGB.HasValue && s.MemTotalGB.HasValue && s.MemTotalGB.Value > 0)
                {
                    double pct = Math.Clamp(s.MemUsedGB.Value / s.MemTotalGB.Value * 100, 0, 100);
                    TxtMem.Text = $"{s.MemUsedGB.Value:0.0}/{s.MemTotalGB.Value:0.0}G {pct:0}%";
                }
                else TxtMem.Text = "--";

                if (s.GpuVramUsedMb.HasValue && s.GpuVramTotalMb.HasValue && s.GpuVramTotalMb.Value > 0)
                    TxtVram.Text = $"{s.GpuVramUsedMb.Value / 1024.0:0.0}/{s.GpuVramTotalMb.Value / 1024.0:0.0}G";
                else TxtVram.Text = "--";

                TxtDiskRead.Text = RateFormat.Compact(s.DiskReadBps ?? 0);
                TxtDiskWrite.Text = RateFormat.Compact(s.DiskWriteBps ?? 0);
                TxtNetUp.Text = RateFormat.Compact(s.NetUpBps ?? 0);
                TxtNetDown.Text = RateFormat.Compact(s.NetDownBps ?? 0);
                TxtHeart.Text = s.HeartRate.HasValue ? $"{s.HeartRate.Value}" : "--";
                if (s.HeartRate.HasValue)
                    TxtHeart.ToolTip = "蓝牙手环心率" + (string.IsNullOrEmpty(s.HeartRateDevice) ? "" : "：" + s.HeartRateDevice);
                else
                    TxtHeart.ToolTip = string.IsNullOrEmpty(s.HeartRateStatus)
                        ? "未连接手环：请在小米手环开启心率广播"
                        : s.HeartRateStatus;
            }
            else
            {
                SetPowerLine(TxtCpu, "--℃", "--W", "--GHz");
                SetPowerLine(TxtGpu, "--℃", "--W", "--GHz");
                TxtMem.Text = "--";
                TxtVram.Text = "--";
                TxtDiskRead.Text = "--";
                TxtDiskWrite.Text = "--";
                TxtNetUp.Text = "--";
                TxtNetDown.Text = "--";
                TxtHeart.Text = "--";
            }

            var f = _fps.Current;
            if (f.Fps.HasValue)
            {
                TxtFps.Text = $"{f.Fps.Value:0}";
                TxtLow.Text = f.Low1.HasValue ? $"{f.Low1.Value:0}" : "--";
                TxtFps.ToolTip = string.IsNullOrEmpty(f.Process) ? "实时帧率" : "当前帧率来源：" + f.Process;
            }
            else
            {
                TxtFps.Text = "--";
                TxtLow.Text = "--";
                TxtFps.ToolTip = string.IsNullOrEmpty(f.Status) ? "未检测到游戏帧" : f.Status;
            }
        }
        catch { }
    }
}