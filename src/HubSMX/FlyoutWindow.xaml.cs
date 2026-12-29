using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace HubSMX;

public partial class FlyoutWindow : Window
{
    private sealed class ChannelUi
    {
        public string Id;
        public Border Card;
        public TextBlock TxtRpm, TxtPwm, BadgeText;
        public Border Badge;
        public Button ChipAuto, ChipCurve;
        public Sparkline Spark;
        public FrameworkElement AutoCtx, CurveCtx;
        // 单个风扇卡片内嵌的曲线编辑器（按当前选中的风扇切换）
        public WrapPanel FanTabs, SrcWrap;
        public string FanTabOrderKey = "";
        public readonly Dictionary<string, Button> FanTabButtons = new();
        public StackPanel CurvePanel;
        public CurveGraph Graph;
        public TextBlock TxtCurveLive;
        public TextBox EdT, EdP;
        public Button BtnDel;
        public readonly Dictionary<string, Button> SrcButtons = new();
        public readonly Dictionary<string, Button> TplButtons = new();
    }

    private readonly FanService _svc;
    private readonly AppConfig _cfg;
    private readonly Action _save;
    private readonly Action _exit;
    private readonly DispatcherTimer _uiTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _trimTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private SensorSnapshot _lastRenderedSnapshot;
    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private DispatcherTimer _hoverShowTimer;
    private readonly Dictionary<int, Button> _pollButtons = new();
    private readonly Dictionary<string, Button> _taskbarItemButtons = new();
    private readonly Dictionary<string, TextBlock> _taskbarItemValueTexts = new();
    private ChannelUi _fanUi;
    private string _selectedFanId = "";
    private bool _showHiddenFans;
    private readonly Dictionary<string, Button> _presetButtons = new();
    private readonly Dictionary<string, Button> _chartButtons = new();
    private string _chartMode = "temp";
    private bool _isInside;
    private DateTime _lastInside = DateTime.MinValue;
    private DateTime _lastTrayHover = DateTime.MinValue;
    private bool _reallyClose;
    private bool _userMoved;
    private DateTime _graceUntil = DateTime.MinValue;
    private bool _resizing;
    private System.Drawing.Point _resizeStartMouse;
    private double _resizeStartHeight, _resizeBottom;
    private bool _syncingCurveEdit;

    // ---- 屏幕亮度（DDC/CI）----
    private BrightnessService _brightness;
    private BrightnessMonitor _brightCur;
    private readonly DispatcherTimer _brightTimer = new() { Interval = TimeSpan.FromMilliseconds(70) };
    private double _brightPendingPercent = -1;
    private DateTime _lastBrightWrite = DateTime.MinValue;
    private DateTime _lastBrightSyncUtc = DateTime.MinValue;
    private bool _brightSyncing;
    private bool _brightUiInitialized;
    private bool _brightAll;

    // ---- 外设识别 / 全屏悬浮看板 / FPS ----
    private PeripheralService _periph;
    private FpsService _fps;
    private DashboardWindow _dashboard;

    public bool HasVisibleOverlay => IsVisible || (_dashboard != null && _dashboard.IsVisible);
    private DateTime _lastPeriphUiTime = DateTime.MinValue;
    private bool _checkingUpdate;

    // ---- 显示器切换 / 每显示器 DPI 工作区（避开 WPF SystemParameters.WorkArea 的过期缓存）----
    private readonly DispatcherTimer _dispRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private int _dispRefreshRemaining;
    private bool _positioning;
    private bool _repositionPending;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const int MONITOR_DEFAULTTOPRIMARY = 1;
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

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
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr hwndInsertAfter, int x, int y, int cx, int cy, uint flags);

    public Action<string, string> Notify { get; set; }

    /// <summary>任务栏悬浮条（由 SmxApp 注入；面板定位与悬停保持要参考它）。</summary>
    public TaskbarStrip Strip { get; set; }

    public int UiTicks;
    public string LastUiError = "";

    public FlyoutWindow(FanService svc, AppConfig cfg, Action save, Action exit)
    {
        _svc = svc;
        _cfg = cfg;
        _save = save;
        _exit = exit;
        InitializeComponent();

        try
        {
            TxtVersion.Text = "v" + UpdateService.CurrentVersion;
            TxtUpdateStatus.Text = $"当前 v{UpdateService.CurrentVersion} · 启动时自动检查更新";
        }
        catch { }

        try
        {
            UpdateService.Checked += OnUpdateChecked;
            Closed += (_, __) =>
            {
                try { UpdateService.Checked -= OnUpdateChecked; } catch { }
            };
            ApplyDownloadCount(UpdateService.LastResult);
        }
        catch { }

        var grad = new LinearGradientBrush(Color.FromArgb(64, 87, 169, 255), Color.FromArgb(0, 87, 169, 255), 90);
        grad.Freeze();
        SparkCpu.Fill = grad;
        SparkGpu.Fill = grad;
        SparkCpu.FixedMin = 20; SparkCpu.FixedMax = 105;
        SparkGpu.FixedMin = 20; SparkGpu.FixedMax = 105;

        _presetButtons["quiet"] = BtnPQuiet;
        _presetButtons["balanced"] = BtnPBalanced;
        _presetButtons["performance"] = BtnPPerf;
        _presetButtons["full"] = BtnPFull;

        _chartButtons["temp"] = BtnChartTemp;
        _chartButtons["power"] = BtnChartPower;
        _chartButtons["net"] = BtnChartNet;
        _chartButtons["disk"] = BtnChartDisk;
        _chartButtons["mem"] = BtnChartMem;
        UpdateChartTabs();

        InitSettingsUi();
        InitBrightnessUi();
        UpdateTitleButtons();

        // 外设识别后台服务；全屏悬浮看板按配置恢复（默认关闭）
        try { _periph = new PeripheralService(); } catch { }
        try { _fps = new FpsService(); } catch { }
        if (_cfg.FullscreenDashboard)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { SetDashboard(true); } catch { }
            }), DispatcherPriority.ApplicationIdle);
        }

        // 窗口高度始终自动适配内容，不再支持手动拖拽拉长
        try
        {
            SizeToContent = SizeToContent.Height;
            UpdateHeightLimits();
            ScrollFans.MaxHeight = 560;
            ScrollSettings.MaxHeight = double.PositiveInfinity;
        }
        catch { }

        _dispRefreshTimer.Tick += (_, __) =>
        {
            try
            {
                RefreshForDisplayChange();
                if (--_dispRefreshRemaining <= 0) _dispRefreshTimer.Stop();
            }
            catch { }
        };

        _uiTimer.Tick += (_, __) =>
        {
            UiTicks++;
            try { if (IsVisible) { RefreshFromLatest(false); UpdatePeripheralUi(); } }
            catch (Exception ex) { LastUiError = ex.ToString(); }
            // 面板可见期间定时回读 DDC/CI 亮度，跟随其它程序（如 MovieSMX 播放页）的硬件亮度修改；
            // 拖动/待写入/刚写入时由 SyncBrightnessFromHardware 内部跳过，只更新界面不回写硬件。
            try
            {
                if (IsVisible && (DateTime.UtcNow - _lastBrightSyncUtc).TotalMilliseconds >= 1000)
                {
                    _lastBrightSyncUtc = DateTime.UtcNow;
                    SyncBrightnessFromHardware();
                }
            }
            catch { }
        };
        _hideTimer.Tick += OnHideTimerTick;
        _trimTimer.Tick += (_, __) =>
        {
            _trimTimer.Stop();
            try { if (!IsVisible && (_dashboard == null || !_dashboard.IsVisible)) MemoryTrim.TrimNow(); }
            catch { }
        };
        MouseEnter += (_, __) => { _isInside = true; _lastInside = DateTime.Now; };
        MouseLeave += (_, __) => { _isInside = false; _lastInside = DateTime.Now; };
        Deactivated += (_, __) => { if (!_cfg.Pinned) _lastInside = DateTime.Now; };
        Activated += (_, __) =>
        {
            try { if (IsVisible) SyncBrightnessFromHardware(); } catch { }
        };
        SizeChanged += (_, __) =>
        {
            if (IsVisible && !_resizing)
            {
                PositionNearTray();
                ScheduleReposition();
            }
        };
        Closing += OnWindowClosing;
    }

    // ---------- 显示与隐藏 ----------

    public void ShowFlyout(bool activate)
    {
        // 悬停展开在前台全屏（游戏/全屏视频）时绝不弹出，避免干扰操作；用户主动点击打开仍允许。
        if (!activate && TaskbarStrip.IsForegroundFullscreen()) return;
        if (!IsVisible)
        {
            _userMoved = false;
            Opacity = 0;
            // 悬停展开时不要抢焦点：抢焦点会触发 Deactivated 并把系统托盘提示关掉，导致面板被反复收起/弹出
            ShowActivated = activate;
            Show();
            UpdateHeightLimits();
            UpdateLayout();
            PositionNearTray();
            Opacity = 1;
            ScheduleReposition();
            // 显示器切换/任务栏重建后，工作区与 DPI 可能稍晚才稳定，做几次延迟校准
            StartDisplayRefresh(3);
        }
        else
        {
            UpdateHeightLimits();
            PositionNearTray();
            ScheduleReposition();
        }
        if (activate)
        {
            Activate();
            Topmost = true;
        }
        _lastInside = DateTime.Now;
        _graceUntil = DateTime.Now.AddMilliseconds(activate ? 1600 : 500);
        _trimTimer.Stop();
        RefreshFromLatest(true);
        UpdatePeripheralUi();
        _uiTimer.Start();
        _hideTimer.Start();
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { if (IsVisible) SyncBrightnessFromHardware(); }
            catch { }
        }), DispatcherPriority.Background);
    }

    public void HideFlyout()
    {
        if (!IsVisible) return;
        _uiTimer.Stop();
        _hideTimer.Stop();
        _userMoved = false;
        Hide();
        _trimTimer.Stop();
        _trimTimer.Start();
    }

    public void CloseForExit()
    {
        _reallyClose = true;
        try { _brightTimer.Stop(); } catch { }
        try { SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; } catch { }
        try { _brightness?.Dispose(); } catch { }
        try { _fps?.Dispose(); } catch { }
        try { _periph?.Dispose(); } catch { }
        try { _dashboard?.CloseForExit(); } catch { }
        try
        {
            if (IsLoaded) Close();
        }
        catch { }
    }

    public void RenderToPng(string path)
    {
        UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(this);
        int w = Math.Max(1, (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX));
        int h = Math.Max(1, (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY));
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        rtb.Render(Root);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
        using var fs = System.IO.File.Create(path);
        enc.Save(fs);
    }

    public void DebugOpenPage(string which)
    {
        if (which == "settings")
        {
            SyncSettingsUi();
            ShowPage(PageSettings);
        }
        else if (which == "curve")
        {
            // 曲线编辑器现在内嵌在主面板，切到“曲线”模式即可看到；这里只负责把演示用的第一路切到曲线并重绘
            var first = _svc.Latest?.Channels?.FirstOrDefault(c => c.Kind == "cpu") ?? _svc.Latest?.Channels?.FirstOrDefault();
            if (first != null)
            {
                var cc = _svc.GetConfig(first.Id);
                if (cc.Mode == FanMode.Auto) { cc.Mode = FanMode.Curve; _svc.Kick(); }
                _selectedFanId = first.Id;
                RefreshFromLatest(true);
                ScheduleReposition();
            }
        }
        else if (which == "expanded")
        {
            _cfg.Expanded = true;
            UpdateTitleButtons();
            RefreshFromLatest(true);
            ScheduleReposition();
        }
        else if (which != null && which.StartsWith("chart-"))
        {
            string mode = which.Substring(6);
            if (_chartButtons.ContainsKey(mode))
            {
                _chartMode = mode;
                UpdateChartTabs();
                UpdateChart(_svc.Latest);
            }
        }
    }

    public void NotifyTrayHover()
    {
        if (TaskbarStrip.IsForegroundFullscreen()) return;
        _lastTrayHover = DateTime.Now;
        if (IsVisible)
        {
            _lastInside = DateTime.Now;
            return;
        }
        if (!_cfg.HoverOpen) return;
        if (_hoverShowTimer == null)
        {
            _hoverShowTimer = new DispatcherTimer();
            _hoverShowTimer.Tick += (_, __) =>
            {
                _hoverShowTimer.Stop();
                if (!IsVisible && _cfg.HoverOpen && !TaskbarStrip.IsForegroundFullscreen()
                    && (DateTime.Now - _lastTrayHover).TotalMilliseconds < 800)
                    ShowFlyout(false);
            };
        }
        _hoverShowTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(0, _cfg.HoverDelayMs));
        _hoverShowTimer.Stop();
        _hoverShowTimer.Start();
    }

    private void OnHideTimerTick(object sender, EventArgs e)
    {
        if (!IsVisible) return;
        if (_cfg.Pinned) return;
        // 进入全屏游戏/全屏视频后自动收起面板，避免悬停面板挡在游戏画面上
        if (TaskbarStrip.IsForegroundFullscreen()) { HideFlyout(); return; }
        if (DateTime.Now < _graceUntil) return;
        if (_isInside || IsMouseOver)
        {
            _lastInside = DateTime.Now;
            return;
        }
        // 鼠标停在托盘图标/通知区域上（还没移进面板）时保持展开，不再 1 秒后自动闪退
        if (TrayArea.IsCursorOverTray())
        {
            _lastInside = DateTime.Now;
            return;
        }
        // 鼠标停在任务栏信息条上时也保持面板展开（悬浮条悬停展开面板的过渡）
        if (Strip != null && Strip.IsCursorOver())
        {
            _lastInside = DateTime.Now;
            return;
        }
        if ((DateTime.Now - _lastInside).TotalMilliseconds > 650)
            HideFlyout();
    }

    private static double WindowDpiScale(IntPtr hwnd)
    {
        try
        {
            uint dpi = GetDpiForWindow(hwnd);
            if (dpi < 96) dpi = 96;
            return dpi / 96.0;
        }
        catch { return 1.0; }
    }

    /// <summary>实时读取主屏工作区（物理像素）和主屏 DPI；不依赖窗口当前所在屏幕或 WPF 缓存的 WorkArea。</summary>
    private static bool TryGetPrimaryWorkAreaPx(out RECT work, out double scale)
    {
        work = default;
        scale = 1.0;
        try
        {
            // hwnd=null + MONITOR_DEFAULTTOPRIMARY 始终返回主显示器
            IntPtr mon = MonitorFromWindow(IntPtr.Zero, MONITOR_DEFAULTTOPRIMARY);
            if (mon == IntPtr.Zero) return false;
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(mon, ref mi)) return false;
            if (mi.rcWork.Right <= mi.rcWork.Left || mi.rcWork.Bottom <= mi.rcWork.Top) return false;
            work = mi.rcWork;
            try
            {
                if (GetDpiForMonitor(mon, MDT_EFFECTIVE_DPI, out uint dx, out uint dy) == 0 && dx >= 96)
                    scale = dx / 96.0;
            }
            catch { }
            return true;
        }
        catch { return false; }
    }

    private Rect GetPrimaryWorkAreaDip()
    {
        try
        {
            if (TryGetPrimaryWorkAreaPx(out var work, out double scale))
            {
                return new Rect(
                    work.Left / scale, work.Top / scale,
                    (work.Right - work.Left) / scale,
                    (work.Bottom - work.Top) / scale);
            }
        }
        catch { }
        return SystemParameters.WorkArea;
    }

    private void UpdateHeightLimits()
    {
        try
        {
            double workH = GetPrimaryWorkAreaDip().Height;
            double maxH = Math.Max(120, workH - 16); // 上下各留 8 DIP，绝不超出工作区
            if (Math.Abs(MaxHeight - maxH) > 0.5) MaxHeight = maxH;
        }
        catch { }
    }

    private void StartDisplayRefresh(int passes)
    {
        try
        {
            _dispRefreshRemaining = Math.Max(1, passes);
            _dispRefreshTimer.Stop();
            _dispRefreshTimer.Start();
        }
        catch { }
    }

    private void RefreshForDisplayChange()
    {
        try
        {
            UpdateHeightLimits();
            if (IsVisible)
            {
                UpdateLayout();
                PositionNearTray();
            }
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
                try
                {
                    RefreshForDisplayChange();
                    StartDisplayRefresh(2);
                }
                catch { }
            }), DispatcherPriority.Loaded);
        }
        catch { }
    }

    private void PositionNearTray()
    {
        if (_positioning) return;
        _positioning = true;
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            if (!TryGetPrimaryWorkAreaPx(out var work, out double targetScale))
            {
                PositionNearTrayFallback();
                return;
            }

            double workHDip = (work.Bottom - work.Top) / targetScale;
            double capDip = Math.Max(120, workHDip - 16);
            if (Math.Abs(MaxHeight - capDip) > 0.5)
            {
                MaxHeight = capDip;
                UpdateLayout();
            }

            double winScale = WindowDpiScale(hwnd);
            if (winScale <= 0) winScale = targetScale;

            int rectW = 0, rectH = 0;
            if (GetWindowRect(hwnd, out var wr))
            {
                rectW = wr.Right - wr.Left;
                rectH = wr.Bottom - wr.Top;
            }

            // 布局刚变化时 GetWindowRect 可能仍是旧尺寸，优先用 WPF 排好的 ActualHeight 计算贴底位置，
            // 这样卡片变长时底边保持不动，向上生长而不是向下穿出屏幕。
            int w = ActualWidth > 0 ? (int)Math.Ceiling(ActualWidth * winScale) : rectW;
            int h = ActualHeight > 0 ? (int)Math.Ceiling(ActualHeight * winScale) : rectH;
            if (w <= 0) w = (int)Math.Round(Math.Max(320, Width) * winScale);
            if (h <= 0) h = (int)Math.Round(600 * winScale);

            int margin = (int)Math.Round(8 * targetScale);
            int availW = Math.Max(1, work.Right - work.Left - margin * 2);
            int availH = Math.Max(1, work.Bottom - work.Top - margin * 2);
            bool needResize = false;
            if (w > availW) { w = availW; needResize = true; }
            if (h > availH)
            {
                double capForWinDip = Math.Max(80, availH / winScale);
                if (MaxHeight > capForWinDip + 0.5)
                {
                    MaxHeight = capForWinDip;
                    UpdateLayout();
                    h = ActualHeight > 0 ? (int)Math.Ceiling(ActualHeight * winScale) : h;
                }
                if (h > availH) { h = availH; needResize = true; }
            }

            int x, y;
            if (!_userMoved)
            {
                x = work.Right - w - margin;
                y = work.Bottom - h - margin;
            }
            else
            {
                x = rectW > 0 ? wr.Left : (work.Right - w - margin);
                y = rectH > 0 ? wr.Top : (work.Bottom - h - margin);
            }

            int minX = work.Left + margin;
            int minY = work.Top + margin;
            int maxX = Math.Max(minX, work.Right - margin - w);
            int maxY = Math.Max(minY, work.Bottom - margin - h);
            x = Math.Clamp(x, minX, maxX);
            y = Math.Clamp(y, minY, maxY);

            // DPI 切换过渡期间如果 HWND 实际尺寸仍超过工作区，兜底强制夹一次，绝不让底边/顶边穿出屏幕。
            if (rectH > availH || rectW > availW) needResize = true;
            if (needResize && (Math.Abs(rectW - w) > 1 || Math.Abs(rectH - h) > 1))
                SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
            else
                SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
        catch { }
        finally { _positioning = false; }
    }

    private void PositionNearTrayFallback()
    {
        try
        {
            var wa = GetPrimaryWorkAreaDip();
            double w = ActualWidth > 0 ? ActualWidth : Math.Max(320, Width);
            double h = ActualHeight > 0 ? ActualHeight : 600;
            double left = _userMoved ? Left : wa.Right - w - 8;
            double top = _userMoved ? Top : wa.Bottom - h - 8;
            Left = Math.Clamp(left, wa.Left + 8, Math.Max(wa.Left + 8, wa.Right - w - 8));
            Top = Math.Clamp(top, wa.Top + 8, Math.Max(wa.Top + 8, wa.Bottom - h - 8));
        }
        catch { }
    }

    private void OnWindowClosing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_reallyClose)
        {
            e.Cancel = true;
            HideFlyout();
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            _userMoved = true;
            try { DragMove(); } catch { }
            PositionNearTray(); // 拖拽也只允许停在屏幕工作区内，不允许拖出屏幕
        }
    }

    // ---------- 顶栏按钮 ----------

    private void BtnPin_Click(object sender, RoutedEventArgs e)
    {
        _cfg.Pinned = !_cfg.Pinned;
        _lastInside = DateTime.Now;
        _save();
        UpdateTitleButtons();
    }

    private void BtnMin_Click(object sender, RoutedEventArgs e) => HideFlyout();

    private void BtnClose_Click(object sender, RoutedEventArgs e) => HideFlyout();

    private void BtnExpand_Click(object sender, RoutedEventArgs e)
    {
        _cfg.Expanded = !_cfg.Expanded;
        _save();
        UpdateTitleButtons();
        RefreshFromLatest(true);
        ScheduleReposition();
    }

    private void UpdateTitleButtons()
    {
        if (_cfg.Pinned)
        {
            BtnPin.Background = UiPalette.AccentSoft;
            BtnPin.Foreground = UiPalette.Accent;
        }
        else
        {
            BtnPin.Background = Brushes.Transparent;
            BtnPin.Foreground = UiPalette.Sub;
        }
        BtnExpand.Content = _cfg.Expanded ? "\uE923" : "\uE922";
        BtnExpand.ToolTip = _cfg.Expanded ? "还原（收起空余接口）" : "展开（显示全部风扇接口）";
    }

    private void ScheduleReposition()
    {
        if (_repositionPending) return;
        _repositionPending = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _repositionPending = false;
            try
            {
                if (!IsVisible) return;
                UpdateHeightLimits();
                UpdateLayout();
                PositionNearTray();
            }
            catch { }
            // 渲染/窗口尺寸异步落地后再补一次，避免 SizeChanged 当下读到旧的 HWND 尺寸
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (!IsVisible) return;
                        UpdateLayout();
                        PositionNearTray();
                    }
                    catch { }
                }), DispatcherPriority.ContextIdle);
            }
            catch { }
        }), DispatcherPriority.Loaded);
    }

    // ---------- 主面板刷新 ----------

    public void RefreshFromLatest(bool force)
    {
        var s = _svc.Latest;
        if (s == null || !s.Ready)
        {
            TxtStatus.Text = "正在读取传感器…";
            return;
        }
        if (!force && ReferenceEquals(s, _lastRenderedSnapshot)) return;
        _lastRenderedSnapshot = s;

        TxtCpuModel.Text = _svc.CpuName ?? "CPU";
        TxtCpuModel.ToolTip = TxtCpuModel.Text;
        TxtGpuModel.Text = _svc.GpuName ?? "GPU";
        TxtGpuModel.ToolTip = TxtGpuModel.Text;

        SetTempTile(s.CpuTemp, TxtCpuTemp, SparkCpu, s.CpuTempHistory);
        TxtCpuSub.Text = JoinLines(
            s.CpuLoad.HasValue ? $"负载 {s.CpuLoad.Value:0}%" : null,
            s.CpuPower.HasValue ? $"{s.CpuPower.Value:0} W" : null,
            s.CpuClockMhz.HasValue ? $"{s.CpuClockMhz.Value / 1000.0:0.##} GHz" : null);

        SetTempTile(s.GpuTemp, TxtGpuTemp, SparkGpu, s.GpuTempHistory);
        TxtGpuSub.Text = JoinLines(
            s.GpuLoad.HasValue ? $"负载 {s.GpuLoad.Value:0}%" : null,
            s.GpuPower.HasValue ? $"{s.GpuPower.Value:0} W" : null,
            s.GpuClockMhz.HasValue ? $"{s.GpuClockMhz.Value / 1000.0:0.##} GHz" : null);

        // 主面板上的副传感器行已移到设置页“附加参数”区域，可按开关添加到任务栏
        if (PageSettings.Visibility == Visibility.Visible) UpdateTaskbarItemValues(s);

        UpdateChart(s);

        AlarmBar.Visibility = s.AlarmActive ? Visibility.Visible : Visibility.Collapsed;
        if (s.AlarmActive) TxtAlarm.Text = "高温保护：" + s.AlarmText;

        var channels = s.Channels ?? new List<ChannelView>();
        bool hasAnyControl = channels.Any(c => c.CanControl);
        if (channels.Count > 0)
        {
            if (string.IsNullOrEmpty(_selectedFanId) || !channels.Any(c => c.Id == _selectedFanId))
            {
                ChannelView pick = null;
                if (!string.IsNullOrEmpty(_cfg.SelectedFanId))
                    pick = channels.FirstOrDefault(c => c.Id == _cfg.SelectedFanId);
                pick ??= channels.FirstOrDefault(c => c.Kind == "cpu" && c.CanControl)
                    ?? channels.FirstOrDefault(c => c.CanControl)
                    ?? channels[0];
                _selectedFanId = pick.Id;
                _cfg.SelectedFanId = pick.Id;
            }
            if (_fanUi == null)
            {
                _fanUi = BuildCard(channels);
                FanList.Children.Add(_fanUi.Card);
            }
            var activeFan = channels.FirstOrDefault(c => c.Id == _selectedFanId) ?? channels[0];
            UpdateCard(_fanUi, activeFan);
            UpdateFanTabs(_fanUi, channels, activeFan);
            _fanUi.Card.Visibility = Visibility.Visible;
        }
        else if (_fanUi != null)
        {
            _fanUi.Card.Visibility = Visibility.Collapsed;
        }
        TxtNoFan.Visibility = !hasAnyControl ? Visibility.Visible : Visibility.Collapsed;

        foreach (var kv in _presetButtons) SetChipActive(kv.Value, kv.Key == _cfg.ActivePreset);

        if (s.Error != null)
        {
            StatusDot.Fill = UiPalette.Hot;
            TxtStatus.Text = "传感器异常：" + s.Error;
        }
        else
        {
            StatusDot.Fill = s.AlarmActive ? UiPalette.Warn : UiPalette.Ok;
            string st = $"驱动正常 · {_cfg.PollMs / 1000.0:0.#}s 刷新";
            if (s.AlarmActive) st += " · 高温保护中";
            if (_cfg.LogCsv) st += " · 记录中";
            TxtStatus.Text = st;
        }
    }

    private static string JoinDot(params string[] parts)
    {
        return string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));
    }

    private static string JoinLines(params string[] parts)
    {
        return string.Join("\n", parts.Where(p => !string.IsNullOrEmpty(p)));
    }

    private void ChartTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tag)
        {
            _chartMode = tag;
            UpdateChartTabs();
            UpdateChart(_svc.Latest);
        }
    }

    private void UpdateChartTabs()
    {
        foreach (var kv in _chartButtons) SetChipActive(kv.Value, kv.Key == _chartMode);
    }

    private void SetChartLegend(bool showA, string labelA, Brush colorA, bool showB, string labelB, Brush colorB)
    {
        ChartDotA.Visibility = showA ? Visibility.Visible : Visibility.Collapsed;
        ChartLabelA.Visibility = showA ? Visibility.Visible : Visibility.Collapsed;
        ChartLabelA.Text = labelA ?? "";
        if (colorA != null) ChartDotA.Fill = colorA;
        ChartDotB.Visibility = showB ? Visibility.Visible : Visibility.Collapsed;
        ChartLabelB.Visibility = showB ? Visibility.Visible : Visibility.Collapsed;
        ChartLabelB.Text = labelB ?? "";
        if (colorB != null) ChartDotB.Fill = colorB;
        ChartTemp.LabelA = labelA ?? "";
        ChartTemp.LabelB = labelB ?? "";
    }

    private void UpdateChart(SensorSnapshot s)
    {
        if (s == null) return;
        ChartTemp.HoverProcessA = null;
        ChartTemp.HoverProcessB = null;
        switch (_chartMode)
        {
            case "power":
                ChartTemp.HoverProcessA = string.IsNullOrEmpty(s.TopCpuProcess) ? null : $"占用最高  {s.TopCpuProcess}";
                ChartTemp.AutoScale = true;
                ChartTemp.AutoStep = 20;
                ChartTemp.TempTicks = false;
                ChartTemp.ShowB = true;
                ChartTemp.Unit = "W";
                ChartTemp.ColorA = UiPalette.Accent;
                ChartTemp.ColorB = UiPalette.Ok;
                ChartTemp.TickFormatter = v => $"{v:0.#}W";
                ChartTemp.ValueFormatter = v => $"{v:0.0}W";
                ChartTemp.Set(s.CpuPowerTrend, s.GpuPowerTrend);
                SetChartLegend(true, "CPU 功率", UiPalette.Accent, true, "GPU 功率", UiPalette.Ok);
                break;
            case "net":
                ChartTemp.AutoScale = true;
                ChartTemp.AutoStep = 0;
                ChartTemp.TempTicks = false;
                ChartTemp.ShowB = true;
                ChartTemp.Unit = "B/s";
                ChartTemp.ColorA = UiPalette.Accent;
                ChartTemp.ColorB = UiPalette.Ok;
                ChartTemp.TickFormatter = v => RateFormat.Axis(v);
                ChartTemp.ValueFormatter = v => RateFormat.PerSec(v);
                ChartTemp.Set(s.NetUpTrend, s.NetDownTrend);
                SetChartLegend(true, "上传", UiPalette.Accent, true, "下载", UiPalette.Ok);
                break;
            case "disk":
                ChartTemp.HoverProcessA = string.IsNullOrEmpty(s.TopDiskReadProcess) ? null : $"读取最高  {s.TopDiskReadProcess}";
                ChartTemp.HoverProcessB = string.IsNullOrEmpty(s.TopDiskWriteProcess) ? null : $"写入最高  {s.TopDiskWriteProcess}";
                ChartTemp.AutoScale = true;
                ChartTemp.AutoStep = 0;
                ChartTemp.TempTicks = false;
                ChartTemp.ShowB = true;
                ChartTemp.Unit = "B/s";
                ChartTemp.ColorA = UiPalette.Purple;
                ChartTemp.ColorB = UiPalette.Warn;
                ChartTemp.TickFormatter = v => RateFormat.Axis(v);
                ChartTemp.ValueFormatter = v => RateFormat.PerSec(v);
                ChartTemp.Set(s.DiskReadTrend, s.DiskWriteTrend);
                SetChartLegend(true, "读取", UiPalette.Purple, true, "写入", UiPalette.Warn);
                break;
            case "mem":
                ChartTemp.HoverProcessA = string.IsNullOrEmpty(s.TopMemProcess) ? null : $"内存最高  {s.TopMemProcess}";
                ChartTemp.AutoScale = false;
                ChartTemp.AutoStep = 0;
                ChartTemp.MinY = 0;
                ChartTemp.MaxY = 100;
                ChartTemp.TempTicks = false;
                ChartTemp.ShowB = false;
                ChartTemp.Unit = "%";
                ChartTemp.ColorA = UiPalette.Ok;
                ChartTemp.TickFormatter = v => $"{v:0}%";
                ChartTemp.ValueFormatter = v => $"{v:0.0}%";
                ChartTemp.Set(s.MemTrend, null);
                SetChartLegend(true, "内存占用", UiPalette.Ok, false, "", UiPalette.Ok);
                break;
            case "temp":
            default:
                ChartTemp.HoverProcessA = string.IsNullOrEmpty(s.TopCpuProcess) ? null : $"占用最高  {s.TopCpuProcess}";
                ChartTemp.AutoScale = false;
                ChartTemp.AutoStep = 0;
                ChartTemp.MinY = 20;
                ChartTemp.MaxY = 105;
                ChartTemp.TempTicks = true;
                ChartTemp.ShowB = true;
                ChartTemp.Unit = "℃";
                ChartTemp.ColorA = UiPalette.Accent;
                ChartTemp.ColorB = UiPalette.Ok;
                ChartTemp.TickFormatter = null;
                ChartTemp.ValueFormatter = v => $"{v:0.0}℃";
                ChartTemp.Set(s.CpuTrend, s.GpuTrend);
                SetChartLegend(true, "CPU", UiPalette.Accent, true, "GPU", UiPalette.Ok);
                break;
        }
        ChartTemp.InvalidateVisual();
    }

    private void SetTempTile(double? temp, TextBlock txt, Sparkline spark, double[] hist)
    {
        txt.Text = temp.HasValue ? temp.Value.ToString("0") : "--";
        txt.Foreground = UiPalette.TempBrush(temp);
        spark.Stroke = temp.HasValue && temp.Value >= 85 ? UiPalette.Hot : temp.HasValue && temp.Value >= 70 ? UiPalette.Warn : UiPalette.Accent;
        spark.Set(hist ?? Array.Empty<double>());
    }

    // ---------- 风扇卡片 ----------

private static string FanTabLabel(ChannelView v)
    {
        string n = v?.Name ?? "";
        if (n.StartsWith("机箱风扇 #", StringComparison.Ordinal))
            return "机箱FAN" + n.Substring("机箱风扇 #".Length);
        if (n.Contains("CPU", StringComparison.OrdinalIgnoreCase)) return "CPUFAN";
        if (n.Contains("水泵", StringComparison.Ordinal)) return "水泵";
        if (n.Contains("显卡")) return "GPUFAN";
        return n;
    }

    private void SelectFan(string id)
    {
        if (string.IsNullOrEmpty(id)) return;
        _selectedFanId = id;
        _cfg.SelectedFanId = id;
        _save();
        RefreshFromLatest(true);
    }

    private ChannelUi BuildCard(IReadOnlyList<ChannelView> channels)
    {
        var ui = new ChannelUi();
        var card = new Border
        {
            Style = (Style)FindResource("CardBorder"),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 6)
        };
        var sp = new StackPanel();
        card.Child = sp;

        // 第一行：左侧风扇切换按钮，右侧转速/占空比
        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tabWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        foreach (var ch in channels)
        {
            var tb = new Button
            {
                Content = FanTabLabel(ch),
                Style = (Style)FindResource("ChipBtn"),
                Height = 22,
                FontSize = 9.5,
                Padding = new Thickness(7, 0, 7, 0),
                Margin = new Thickness(0, 0, 4, 3),
                Tag = ch.Id,
                Focusable = false
            };
            string cid = ch.Id;
            tb.Click += (_, __) => SelectFan(cid);
            tb.PreviewMouseRightButtonUp += (_, e) =>
            {
                e.Handled = true;
                ToggleFanHidden(cid);
            };
            ui.FanTabButtons[cid] = tb;
            tabWrap.Children.Add(tb);
        }
        ui.FanTabs = tabWrap;
        Grid.SetColumn(tabWrap, 0);
        topRow.Children.Add(tabWrap);

        // 状态徽标保留对象供刷新逻辑写入，但不再显示在界面上（模式由下方“自动/曲线”按钮体现）
        ui.Badge = new Border();
        ui.BadgeText = new TextBlock { Text = "自动", FontSize = 10, Foreground = UiPalette.Sub };
        ui.Badge.Child = ui.BadgeText;

        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6, 0, 0, 3) };
        ui.TxtRpm = new TextBlock { Text = "--", FontSize = 17, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"), Foreground = UiPalette.Text, VerticalAlignment = VerticalAlignment.Bottom };
        var unit = new TextBlock { Text = "RPM", FontSize = 9, Foreground = UiPalette.Dim, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(2, 0, 0, 2) };
        ui.TxtPwm = new TextBlock { Text = "—", FontSize = 10.5, Foreground = UiPalette.Sub, Width = 38, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
        right.Children.Add(ui.TxtRpm);
        right.Children.Add(unit);
        right.Children.Add(ui.TxtPwm);
        Grid.SetColumn(right, 1);
        topRow.Children.Add(right);
        sp.Children.Add(topRow);

        // 自动/曲线切换按钮已移除：统一按曲线控制，内嵌曲线编辑器
        var ep = new StackPanel { Margin = new Thickness(0, 2, 0, 0), Visibility = Visibility.Visible };

        var srcWrap = new WrapPanel();
        foreach (var (key, label) in TempSources.All)
        {
            var sb = new Button
            {
                Content = label,
                Style = (Style)FindResource("ChipBtn"),
                Height = 19,
                FontSize = 9.5,
                Padding = new Thickness(7, 0, 7, 0),
                Margin = new Thickness(0, 0, 4, 4),
                Tag = key
            };
            string k = key;
            sb.Click += (_, __) => { if (!string.IsNullOrEmpty(_selectedFanId)) OnCurveSourceChanged(_selectedFanId, k); };
            ui.SrcButtons[key] = sb;
            srcWrap.Children.Add(sb);
        }
        ui.SrcWrap = srcWrap;
        ep.Children.Add(srcWrap);

        ui.Graph = new CurveGraph { Height = 168, Margin = new Thickness(0, 0, 0, 0) };
        ui.Graph.PointsChanged += () => { if (!string.IsNullOrEmpty(_selectedFanId)) OnCurveDragged(_selectedFanId, ui); };
        ui.Graph.SelectionChanged += () => SyncCurveSelection(ui);
        ep.Children.Add(ui.Graph);

        // 选中点精确编辑行
        var selRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 4, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        selRow.Children.Add(new TextBlock { Text = "选中点", FontSize = 10, Foreground = UiPalette.Sub, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        TextBox MakeNumBox()
        {
            return new TextBox
            {
                Width = 40,
                Height = 20,
                FontSize = 10,
                Background = UiPalette.Frozen("#18212E"),
                Foreground = UiPalette.Text,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(4, 2, 4, 0),
                TextAlignment = TextAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                CaretBrush = UiPalette.Accent,
                IsEnabled = false
            };
        }
        ui.EdT = MakeNumBox();
        ui.EdP = MakeNumBox();
        selRow.Children.Add(ui.EdT);
        selRow.Children.Add(new TextBlock { Text = "℃", FontSize = 10, Foreground = UiPalette.Sub, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 8, 0) });
        selRow.Children.Add(ui.EdP);
        selRow.Children.Add(new TextBlock { Text = "%", FontSize = 10, Foreground = UiPalette.Sub, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 8, 0) });
        ui.BtnDel = new Button
        {
            Content = "删除点",
            Style = (Style)FindResource("ChipBtn"),
            Height = 19,
            FontSize = 9.5,
            Padding = new Thickness(8, 0, 8, 0),
            Foreground = UiPalette.Sub
        };
        ui.BtnDel.Click += (_, __) =>
        {
            if (string.IsNullOrEmpty(_selectedFanId)) return;
            if (ui.Graph.RemoveSelected())
            {
                _svc.ResetCurveState(_selectedFanId);
                SyncCurveSelection(ui);
            }
        };
        selRow.Children.Add(ui.BtnDel);
        selRow.Children.Add(new TextBlock { Text = "· 点空白加点 · 右键删点", FontSize = 9.5, Foreground = UiPalette.Dim, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        ep.Children.Add(selRow);

        ui.EdT.LostFocus += (_, __) => { if (!string.IsNullOrEmpty(_selectedFanId)) CommitCurveEdit(_selectedFanId, ui, true); };
        ui.EdP.LostFocus += (_, __) => { if (!string.IsNullOrEmpty(_selectedFanId)) CommitCurveEdit(_selectedFanId, ui, false); };
        ui.EdT.KeyDown += (_, e) => { if (e.Key == Key.Enter && !string.IsNullOrEmpty(_selectedFanId)) { CommitCurveEdit(_selectedFanId, ui, true); e.Handled = true; } };
        ui.EdP.KeyDown += (_, e) => { if (e.Key == Key.Enter && !string.IsNullOrEmpty(_selectedFanId)) { CommitCurveEdit(_selectedFanId, ui, false); e.Handled = true; } };

        ui.TxtCurveLive = new TextBlock { Text = "", FontSize = 9.5, Foreground = UiPalette.Sub, Margin = new Thickness(2, 3, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, Visibility = Visibility.Collapsed };
        // 曲线下方实时温升/占空比说明已移除，不再加入布局

        var tplRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        foreach (var (key, label) in CurvePresets.All)
        {
            var tb = new Button
            {
                Content = label + "模板",
                Style = (Style)FindResource("ChipBtn"),
                Height = 20,
                FontSize = 9.5,
                Padding = new Thickness(8, 0, 8, 0),
                Margin = new Thickness(0, 0, 5, 0),
                Tag = key
            };
            string k = key;
            tb.Click += (_, __) => { if (!string.IsNullOrEmpty(_selectedFanId)) OnCurveTemplateClicked(_selectedFanId, ui, k); };
            ui.TplButtons[key] = tb;
            tplRow.Children.Add(tb);
        }
        tplRow.Children.Add(new TextBlock { Text = "改完即生效并自动保存", FontSize = 9.5, Foreground = UiPalette.Dim, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) });
        ep.Children.Add(tplRow);

        ui.CurvePanel = ep;
        sp.Children.Add(ep);

        ui.Spark = new Sparkline { Height = 14, Margin = new Thickness(0, 3, 0, 0), Stroke = UiPalette.Accent, FixedMin = 0 };
        sp.Children.Add(ui.Spark);

        ui.Card = card;
        return ui;
    }

    private void UpdateCard(ChannelUi ui, ChannelView v)
    {
        ui.Id = v.Id;
        var cc = _svc.GetConfig(v.Id);
        bool noFan = !v.HasFan;
        var mode = cc.Mode == FanMode.Manual ? FanMode.Curve : cc.Mode;

        ui.TxtRpm.Text = v.Rpm.HasValue ? Math.Round(v.Rpm.Value).ToString("0") : "--";
        ui.TxtRpm.Foreground = noFan ? UiPalette.Dim : UiPalette.Text;
        ui.TxtPwm.Text = v.Pwm.HasValue ? $"{v.Pwm.Value:0}%" : "—";

        if (v.AlarmOverride)
        {
            ui.Badge.Background = UiPalette.HotSoft;
            ui.BadgeText.Text = "高温保护";
            ui.BadgeText.Foreground = UiPalette.Hot;
        }
        else if (noFan)
        {
            ui.Badge.Background = UiPalette.DimBg;
            ui.BadgeText.Text = "未接风扇";
            ui.BadgeText.Foreground = UiPalette.Dim;
        }
        else if (mode == FanMode.Curve)
        {
            ui.Badge.Background = UiPalette.OkSoft;
            ui.BadgeText.Text = "曲线";
            ui.BadgeText.Foreground = UiPalette.Ok;
        }
        else
        {
            ui.Badge.Background = UiPalette.ChipBg;
            ui.BadgeText.Text = "自动";
            ui.BadgeText.Foreground = UiPalette.Sub;
        }

        // 模式固定为曲线：不再显示自动/曲线切换按钮与提示
        ui.CurvePanel.Visibility = Visibility.Visible;

        foreach (var kv in ui.SrcButtons)
            kv.Value.Visibility = TempSources.AllowedForKind(v.Kind, kv.Key) ? Visibility.Visible : Visibility.Collapsed;

        if (mode == FanMode.Curve)
        {
            if (cc.Points == null || cc.Points.Count < 2) cc.Points = CurvePresets.Get("balanced");
            if (!ReferenceEquals(ui.Graph.Points, cc.Points))
            {
                ui.Graph.Points = cc.Points;
                ui.Graph.SelectedIndex = -1;
                ui.Graph.InvalidateVisual();
            }
            UpdateCurveLive(ui, cc);
            SyncCurveSelection(ui);
        }

        bool showSpark = v.HasFan && v.RpmHistory != null && v.RpmHistory.Length >= 2;
        ui.Spark.Visibility = showSpark ? Visibility.Visible : Visibility.Collapsed;
        if (showSpark) ui.Spark.Set(v.RpmHistory);
    }
    private static bool IsFanRunning(ChannelView v)
        => v != null && v.HasFan && v.Rpm.HasValue && v.Rpm.Value > 1;

    private void UpdateFanTabs(ChannelUi ui, IReadOnlyList<ChannelView> channels, ChannelView activeFan)
    {
        if (ui == null) return;
        if (_cfg.HiddenFanIds == null) _cfg.HiddenFanIds = new List<string>();
        var hidden = new HashSet<string>(_cfg.HiddenFanIds, StringComparer.OrdinalIgnoreCase);

        // 能识别到在转的风扇排前面；其余保持原顺序（OrderByDescending 是稳定排序）
        var ordered = channels.OrderByDescending(IsFanRunning).ToList();
        string key = string.Join("|", ordered.Select(c => c.Id));
        if (ui.FanTabOrderKey != key)
        {
            ui.FanTabOrderKey = key;
            ui.FanTabs.Children.Clear();
            foreach (var c in ordered)
                if (ui.FanTabButtons.TryGetValue(c.Id, out var btn))
                    ui.FanTabs.Children.Add(btn);
        }

        foreach (var c in ordered)
        {
            if (!ui.FanTabButtons.TryGetValue(c.Id, out var btn)) continue;
            bool isHidden = hidden.Contains(c.Id);
            bool active = activeFan != null && c.Id == activeFan.Id;
            btn.Visibility = (!isHidden || _showHiddenFans) ? Visibility.Visible : Visibility.Collapsed;
            btn.ToolTip = isHidden ? "已隐藏，右键恢复显示" : "右键可隐藏此风扇按钮";
            if (active) SetChipActive(btn, true);
            else if (IsFanRunning(c))
            {
                btn.Background = UiPalette.RunningBlueSoft;
                btn.Foreground = UiPalette.RunningBlue;
            }
            else
            {
                btn.Background = UiPalette.ChipBg;
                btn.Foreground = UiPalette.Sub;
            }
            btn.Opacity = isHidden && _showHiddenFans ? 0.55 : 1;
        }

        bool anyHidden = hidden.Count > 0;
        BtnShowHiddenFan.Content = _showHiddenFans ? "收起隐藏" : "显示隐藏";
        BtnShowHiddenFan.Opacity = anyHidden || _showHiddenFans ? 1 : 0.5;
    }

    private void ToggleFanHidden(string id)
    {
        if (string.IsNullOrEmpty(id)) return;
        if (_cfg.HiddenFanIds == null) _cfg.HiddenFanIds = new List<string>();
        if (_cfg.HiddenFanIds.Contains(id, StringComparer.OrdinalIgnoreCase))
            _cfg.HiddenFanIds.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        else
            _cfg.HiddenFanIds.Add(id);

        // 把当前选中的风扇隐藏后，自动切到第一块还看得见的风扇
        var hidden = new HashSet<string>(_cfg.HiddenFanIds, StringComparer.OrdinalIgnoreCase);
        if (hidden.Contains(_selectedFanId) && !_showHiddenFans)
        {
            var channels = _svc.Latest?.Channels ?? new List<ChannelView>();
            var next = channels.Where(c => !hidden.Contains(c.Id)).OrderByDescending(IsFanRunning).FirstOrDefault();
            if (next != null)
            {
                _selectedFanId = next.Id;
                _cfg.SelectedFanId = next.Id;
            }
        }
        _save();
        RefreshFromLatest(true);
    }

    private void BtnShowHiddenFan_Click(object sender, RoutedEventArgs e)
    {
        _showHiddenFans = !_showHiddenFans;
        RefreshFromLatest(true);
    }

    private static void SetChipActive(Button b, bool active)
    {
        if (active)
        {
            b.Background = UiPalette.AccentDeep;
            b.Foreground = Brushes.White;
        }
        else
        {
            b.Background = UiPalette.ChipBg;
            b.Foreground = UiPalette.Sub;
        }
    }

    private void OnModeClicked(string id, FanMode mode)
    {
        if (string.IsNullOrEmpty(id)) return;
        var cc = _svc.GetConfig(id);
        cc.Mode = mode == FanMode.Manual ? FanMode.Curve : mode;
        if (cc.Mode == FanMode.Curve)
        {
            if (cc.Points == null || cc.Points.Count < 2)
                cc.Points = CurvePresets.Get("balanced");
            _svc.ResetCurveState(id);
        }
        _cfg.ActivePreset = "";
        _save();
        _svc.Kick();
        RefreshFromLatest(true);
    }

    // ---------- 预设与底栏 ----------

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string key)
        {
            _svc.ApplyPreset(key);
            _save();
            RefreshFromLatest(true);
        }
    }

    public void ApplyExternalPreset(string key)
    {
        if (string.Equals(key, "auto", StringComparison.OrdinalIgnoreCase))
            _svc.RestoreAllAuto();
        else
            _svc.ApplyPreset(key.ToLowerInvariant());
        _save();
        RefreshFromLatest(true);
    }

    private void BtnAllAuto_Click(object sender, RoutedEventArgs e)
    {
        _svc.RestoreAllAuto();
        _save();
        RefreshFromLatest(true);
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        SyncSettingsUi();
        ShowPage(PageSettings);
    }

    private async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_checkingUpdate) return;
        _checkingUpdate = true;
        try
        {
            BtnCheckUpdate.IsEnabled = false;
            BtnCheckUpdate.Content = "检查中…";
            TxtUpdateStatus.Text = $"当前 v{UpdateService.CurrentVersion} · 正在检查…";
            var r = await UpdateService.CheckAsync();
            if (r.UpdateAvailable)
            {
                TxtUpdateStatus.Text = $"发现新版本 v{r.LatestVersion}";
                UpdateDialog.ShowUpdate(r);
            }
            else if (r.Success)
            {
                TxtUpdateStatus.Text = $"当前已是最新版本 v{UpdateService.CurrentVersion}";
            }
            else
            {
                TxtUpdateStatus.Text = "检查失败，请检查网络连接";
            }
        }
        catch
        {
            try { TxtUpdateStatus.Text = "检查失败，请检查网络连接"; } catch { }
        }
        finally
        {
            _checkingUpdate = false;
            try
            {
                BtnCheckUpdate.IsEnabled = true;
                BtnCheckUpdate.Content = "检查更新";
            }
            catch { }
        }
    }

    private void OnUpdateChecked(UpdateCheckResult r)
    {
        try
        {
            if (Dispatcher.CheckAccess()) ApplyDownloadCount(r);
            else Dispatcher.BeginInvoke(new Action(() => ApplyDownloadCount(r)));
        }
        catch { }
    }

    private void ApplyDownloadCount(UpdateCheckResult r)
    {
        try
        {
            if (TxtDownloadCount == null) return;
            if (r != null && r.DownloadCount >= 0)
                TxtDownloadCount.Text = $"下载 {r.DownloadCount:N0} 次";
        }
        catch { }
    }

    private void BtnRepo_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(UpdateService.RepoUrl) { UseShellExecute = true });
        }
        catch { }
    }

    private void BtnExit_Click(object sender, RoutedEventArgs e) => _exit();

    private void ShowPage(UIElement page)
    {
        PageSettings.Visibility = page == PageSettings ? Visibility.Visible : Visibility.Collapsed;
        MainPanel.Visibility = page == null ? Visibility.Visible : Visibility.Collapsed;
        if (page == PageSettings) UpdateTaskbarItemValues();
        if (IsVisible) ScheduleReposition();
    }

    // ---------- 设置页 ----------

    private void InitSettingsUi()
    {
        SlCpuLimit.Min = 70;
        SlCpuLimit.Max = 100;
        SlCpuLimit.Value = Math.Clamp(_cfg.CpuLimit, 70, 100);
        SlGpuLimit.Min = 60;
        SlGpuLimit.Max = 98;
        SlGpuLimit.Value = Math.Clamp(_cfg.GpuLimit, 60, 98);

        SlCpuLimit.ValueChanged += v =>
        {
            _cfg.CpuLimit = v;
            TxtCpuLimit.Text = $"{v:0}℃";
            _save();
            _svc.Kick();
        };
        SlGpuLimit.ValueChanged += v =>
        {
            _cfg.GpuLimit = v;
            TxtGpuLimit.Text = $"{v:0}℃";
            _save();
            _svc.Kick();
        };

        SlDashOpacity.Min = 20;
        SlDashOpacity.Max = 100;
        SlDashOpacity.Value = Math.Clamp(_cfg.DashboardOpacity * 100, 20, 100);
        TxtDashOpacity.Text = $"{SlDashOpacity.Value:0}%";
        SlDashOpacity.Interactive = _cfg.FullscreenDashboard;
        SlDashOpacity.ValueChanged += v =>
        {
            _cfg.DashboardOpacity = Math.Clamp(v / 100.0, 0.2, 1.0);
            TxtDashOpacity.Text = $"{v:0}%";
            try { _dashboard?.SetOpacity(_cfg.DashboardOpacity); } catch { }
            _save();
        };

        _pollButtons[1000] = SetPoll1;
        _pollButtons[1500] = SetPoll15;
        _pollButtons[2000] = SetPoll2;
        _pollButtons[3000] = SetPoll3;

        void AddTaskbarItemRow(StackPanel parent, TaskbarItemDef def)
        {
            var row = new Grid { Height = 26, Margin = new Thickness(0, 0, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(154) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var b = new Button
            {
                Content = def.Label,
                Style = (Style)FindResource("ChipBtn"),
                Width = 154,
                Height = 24,
                FontSize = 11.5,
                Padding = new Thickness(8, 0, 8, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Focusable = false,
                Tag = def.Key
            };
            b.Click += TaskbarItem_Click;
            Grid.SetColumn(b, 0);
            row.Children.Add(b);
            _taskbarItemButtons[def.Key] = b;

            var val = new TextBlock
            {
                Text = "—",
                FontSize = 11.5,
                Foreground = (Brush)FindResource("SubB"),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(6, 0, 2, 0)
            };
            Grid.SetColumn(val, 1);
            row.Children.Add(val);
            _taskbarItemValueTexts[def.Key] = val;

            parent.Children.Add(row);
        }

        TaskbarItemPanel.Children.Clear();
        _taskbarItemButtons.Clear();
        _taskbarItemValueTexts.Clear();
        foreach (var def in TaskbarItems.All)
            AddTaskbarItemRow(TaskbarItemPanel, def);
        SyncSettingsUi();
    }

    // ---------- 屏幕亮度（DDC/CI） ----------

    private void InitBrightnessUi()
    {
        try
        {
            _brightness = new BrightnessService();
        }
        catch
        {
            _brightness = null;
        }
        SlBrightness.ValueChanged += OnBrightnessSliderChanged;
        _brightTimer.Tick += (_, __) =>
        {
            _brightTimer.Stop();
            FlushBrightnessPending();
        };
        try { SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged; } catch { }
        RefreshBrightnessUi(false);
    }

    private void OnDisplaySettingsChanged(object sender, EventArgs e)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    if (_brightness == null) _brightness = new BrightnessService();
                    else _brightness.Refresh();
                    RefreshBrightnessUi(true);
                }
                catch { }
                try
                {
                    RefreshForDisplayChange();
                    // Win+P / 分辨率切换后 WorkArea 与 DPI 可能延迟稳定，多补几次校准
                    StartDisplayRefresh(4);
                }
                catch { }
            }));
        }
        catch { }
    }

    private void RefreshBrightnessUi(bool readHardware)
    {
        try
        {
            var monitors = _brightness?.Monitors;
            if (monitors == null || monitors.Count == 0)
            {
                _brightCur = null;
                SlBrightness.Visibility = Visibility.Collapsed;
                BrMonitors.Visibility = Visibility.Collapsed;
                TxtBrightVal.Text = "--";
                TxtBrightMonitor.Text = "";
                TxtBrightNote.Text = "未检测到支持 DDC/CI 亮度调节的显示器";
                TxtBrightNote.Visibility = Visibility.Visible;
                return;
            }

            var settable = monitors.Where(m => m.CanSet).ToList();
            bool allMode = _cfg.BrightnessAll && settable.Count > 1;
            _brightAll = allMode;

            // 「全部」模式用主屏（或第一块可控屏）作为读数代表；单屏/单屏可调则回落到正常选择
            BrightnessMonitor pick = null;
            if (allMode)
            {
                pick = monitors.FirstOrDefault(m => m.IsPrimary && m.CanSet) ?? settable[0];
            }
            else
            {
                // 尽量保持当前选择；否则优先主屏，再找第一个支持调节的显示器
                if (_brightCur != null) pick = monitors.FirstOrDefault(m => m.Id == _brightCur.Id);
                if (pick == null && !string.IsNullOrEmpty(_cfg.BrightnessMonitorId))
                    pick = monitors.FirstOrDefault(m => m.Id == _cfg.BrightnessMonitorId);
                if (pick == null) pick = monitors.FirstOrDefault(m => m.IsPrimary && m.CanSet);
                if (pick == null) pick = monitors.FirstOrDefault(m => m.CanSet);
                if (pick == null) pick = monitors[0];
            }
            bool changedMonitor = _brightCur == null || !ReferenceEquals(pick, _brightCur);
            _brightCur = pick;
            _brightPendingPercent = -1;
            _brightTimer.Stop();

            if (readHardware || changedMonitor)
            {
                try { _brightness.ReadCurrent(pick); } catch { }
            }

            SlBrightness.Visibility = Visibility.Visible;
            SlBrightness.Interactive = allMode ? settable.Count > 0 : pick.CanSet;
            // 仅首次（冷启动）允许用上次记录值兜底；运行期回读/刷新一律以硬件实际读数为准（包含明确的 0%）
            bool allowColdFallback = !_brightUiInitialized;
            _brightUiInitialized = true;
            int shownPct = allowColdFallback ? EffectiveBrightPercent(pick) : pick.Percent;
            _brightSyncing = true;
            SlBrightness.Value = shownPct;
            _brightSyncing = false;
            TxtBrightVal.Text = $"{shownPct}%";
            TxtBrightMonitor.Text = allMode ? $"全部显示器 · {settable.Count} 台" : pick.Label;

            if (allMode)
            {
                TxtBrightNote.Visibility = Visibility.Collapsed;
            }
            else if (!pick.CanSet)
            {
                TxtBrightNote.Text = "该显示器不支持 DDC/CI 亮度调节";
                TxtBrightNote.Visibility = Visibility.Visible;
            }
            else if (settable.Count == 0)
            {
                TxtBrightNote.Text = "未检测到支持 DDC/CI 亮度调节的显示器";
                TxtBrightNote.Visibility = Visibility.Visible;
            }
            else
            {
                TxtBrightNote.Visibility = Visibility.Collapsed;
            }

            // 多块显示器时才显示切换按钮
            BrMonitors.Children.Clear();
            if (monitors.Count > 1)
            {
                int idx = 0;
                var modelCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var mm in monitors)
                {
                    if (string.IsNullOrEmpty(mm.Model)) continue;
                    modelCounts.TryGetValue(mm.Model, out int c);
                    modelCounts[mm.Model] = c + 1;
                }
                if (settable.Count > 1)
                {
                    var allBtn = new Button
                    {
                        Content = "全部",
                        Style = (Style)FindResource("ChipBtn"),
                        Height = 22,
                        FontSize = 10,
                        Padding = new Thickness(8, 0, 8, 0),
                        Margin = new Thickness(0, 0, 4, 4),
                        Tag = "ALL",
                        Focusable = false,
                        IsEnabled = true
                    };
                    SetChipActive(allBtn, allMode);
                    allBtn.Click += (s, __) =>
                    {
                        _cfg.BrightnessAll = true;
                        _save();
                        _brightCur = null;
                        RefreshBrightnessUi(true);
                    };
                    BrMonitors.Children.Add(allBtn);
                }
                foreach (var m in monitors)
                {
                    idx++;
                    string name;
                    if (!string.IsNullOrEmpty(m.Model))
                    {
                        name = m.Model;
                        if (modelCounts.TryGetValue(m.Model, out int mc) && mc > 1) name = $"{name} {idx}";
                        if (m.IsPrimary) name = "主屏 · " + name;
                    }
                    else
                    {
                        name = $"显示器 {idx}";
                    }
                    var b = new Button
                    {
                        Content = m.CanSet ? name : $"{name}（不支持）",
                        Style = (Style)FindResource("ChipBtn"),
                        Height = 22,
                        FontSize = 10,
                        Padding = new Thickness(8, 0, 8, 0),
                        Margin = new Thickness(0, 0, 4, 4),
                        Tag = m,
                        Focusable = false,
                        IsEnabled = true
                    };
                    SetChipActive(b, !allMode && ReferenceEquals(m, pick));
                    b.Click += (s, __) =>
                    {
                        if (s is Button bb && bb.Tag is BrightnessMonitor mm)
                        {
                            _cfg.BrightnessAll = false;
                            _cfg.BrightnessMonitorId = mm.Id;
                            _save();
                            _brightCur = mm;
                            RefreshBrightnessUi(true);
                        }
                    };
                    BrMonitors.Children.Add(b);
                }
                BrMonitors.Visibility = Visibility.Visible;
            }
            else
            {
                BrMonitors.Visibility = Visibility.Collapsed;
            }
        }
        catch { }
    }

    private void OnBrightnessSliderChanged(double value)
    {
        if (_brightSyncing) return;
        TxtBrightVal.Text = $"{value:0}%";
        if (_brightAll)
        {
            if (_brightness == null || !_brightness.Monitors.Any(m => m.CanSet)) return;
        }
        else if (_brightCur == null || !_brightCur.CanSet) return;
        _brightPendingPercent = value;
        var now = DateTime.UtcNow;
        if ((now - _lastBrightWrite).TotalMilliseconds >= 70)
        {
            _brightTimer.Stop();
            FlushBrightnessPending();
        }
        else
        {
            _brightTimer.Stop();
            _brightTimer.Interval = TimeSpan.FromMilliseconds(70);
            _brightTimer.Start();
        }
    }

    private void FlushBrightnessPending()
    {
        if (_brightPendingPercent < 0) return;
        double pct = _brightPendingPercent;
        _brightPendingPercent = -1;
        bool ok;
        if (_brightAll)
        {
            var targets = _brightness?.Monitors.Where(m => m.CanSet).ToList();
            if (_brightness == null || targets == null || targets.Count == 0) { TxtBrightNote.Visibility = Visibility.Visible; TxtBrightNote.Text = "未检测到支持 DDC/CI 亮度调节的显示器"; return; }
            bool any = false, all = true;
            foreach (var tm in targets)
            {
                bool one = false;
                try { one = _brightness.SetPercent(tm, pct); } catch { }
                if (one) any = true; else all = false;
            }
            ok = any && all;
            if (any && !all)
            {
                TxtBrightNote.Text = "部分显示器写入亮度失败（可能休眠或 DDC/CI 被占用）";
                TxtBrightNote.Visibility = Visibility.Visible;
            }
        }
        else
        {
            ok = _brightCur != null && _brightCur.CanSet && _brightness != null && _brightness.SetPercent(_brightCur, pct);
        }
        _lastBrightWrite = DateTime.UtcNow;
        if (!ok)
        {
            TxtBrightNote.Text = "写入亮度失败：显示器可能休眠或 DDC/CI 被占用";
            TxtBrightNote.Visibility = Visibility.Visible;
        }
        else
        {
            if (TxtBrightNote.Visibility == Visibility.Visible && TxtBrightNote.Text.StartsWith("写入亮度失败"))
                TxtBrightNote.Visibility = Visibility.Collapsed;
            int saved = (int)Math.Round(pct);
            if (_cfg.BrightnessLastPercent != saved)
            {
                _cfg.BrightnessLastPercent = saved;
                try { _save(); } catch { }
            }
        }
    }

    /// <summary>部分显示器冷启动时 DDC 读数为 0（实际并非 0%），此时用上次记录的值兜底显示。</summary>
    private int EffectiveBrightPercent(BrightnessMonitor m)
    {
        if (m == null) return 0;
        if (m.Value <= 0 && m.Min == 0 && _cfg.BrightnessLastPercent > 0)
            return Math.Clamp(_cfg.BrightnessLastPercent, 0, 100);
        return m.Percent;
    }

    private void SyncBrightnessFromHardware()
    {
        var cur = _brightCur;
        if (cur == null || !cur.CanSet) return;
        // 用户正在拖滑块 / 有防抖待写入 / 刚写完：跳过回读，避免和用户操作打架或把旧读数写回界面
        if (_brightPendingPercent >= 0 || _brightTimer.IsEnabled || SlBrightness.Dragging) return;
        if ((DateTime.UtcNow - _lastBrightWrite).TotalMilliseconds < 400) return;
        if (_brightness == null || !_brightness.ReadCurrent(cur)) return;

        // 运行时明确读到 0% 就显示 0%，不再用 BrightnessLastPercent 兜底
        int shown = cur.Percent;
        if (Math.Abs(SlBrightness.Value - shown) > 0.01)
        {
            _brightSyncing = true;
            SlBrightness.Value = shown;
            _brightSyncing = false;
        }
        TxtBrightVal.Text = $"{shown}%";

        // 记录最近一次真实亮度，供下次冷启动异常时兜底；只更新配置，不写硬件
        if (_cfg.BrightnessLastPercent != shown)
        {
            _cfg.BrightnessLastPercent = shown;
            try { _save(); } catch { }
        }
    }

    private void SyncSettingsUi()
    {
        StyleToggle(SetHover, _cfg.HoverOpen);
        StyleToggle(SetDblClickStrip, _cfg.DoubleClickStripOpen);
        StyleToggle(SetPeriph, _cfg.ShowPeripheralCard);
        PeriphCard.Visibility = _cfg.ShowPeripheralCard ? Visibility.Visible : Visibility.Collapsed;
        StyleToggle(SetFullDash, _cfg.FullscreenDashboard);
        TxtDashOpacity.Text = $"{Math.Clamp(_cfg.DashboardOpacity, 0.2, 1.0) * 100:0}%";
        var dashVis = _cfg.FullscreenDashboard ? Visibility.Visible : Visibility.Collapsed;
        DashOpacityPanel.Visibility = dashVis;
        DashOpacitySep.Visibility = dashVis;
        SlDashOpacity.Interactive = _cfg.FullscreenDashboard;
        StyleToggle(SetStrip, _cfg.ShowTaskbarStrip);
        StyleToggle(SetAlarm, _cfg.AlarmEnabled);
        StyleToggle(SetCsv, _cfg.LogCsv);
        StyleToggle(SetAutoStart, Autostart.IsEnabled());
        StyleToggle(SetTrayPromote, _cfg.TrayPromoted);
        TxtCpuLimit.Text = $"{_cfg.CpuLimit:0}℃";
        TxtGpuLimit.Text = $"{_cfg.GpuLimit:0}℃";
        foreach (var kv in _pollButtons) SetChipActive(kv.Value, kv.Key == _cfg.PollMs);
        TxtCsvPath.Text = _cfg.LogCsv
            ? "日志目录：" + SettingsStore.LogDir
            : "日志目录（未开启）：" + SettingsStore.LogDir;
        TxtHwInfo.Text = "硬件：" + _svc.HwSummary;
        foreach (var kv in _taskbarItemButtons)
        {
            bool on = TaskbarItems.IsOn(_cfg, kv.Key);
            SetChipActive(kv.Value, on);
            if (_taskbarItemValueTexts.TryGetValue(kv.Key, out var vt)) vt.Opacity = on ? 1 : 0.55;
        }
        TxtTaskbarItemHint.Text = _cfg.ShowTaskbarStrip ? "右侧实时数值（点选开关）" : "先打开上方任务栏展示条";
        TxtTaskbarItemHint.Opacity = _cfg.ShowTaskbarStrip ? 1 : 0.6;
        if (TaskbarItemPanel != null) TaskbarItemPanel.Opacity = _cfg.ShowTaskbarStrip ? 1 : 0.55;
    }

    private void TaskbarItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string key) return;
        bool on = !TaskbarItems.IsOn(_cfg, key);
        TaskbarItems.Set(_cfg, key, on);
        _save();
        SyncSettingsUi();
        UpdateTaskbarItemValues();
        try { Strip?.NotifyConfigChanged(); } catch { }
    }

    /// <summary>仅在设置页可见时刷新各任务栏开关右侧的实时数值，不打开设置不计算。</summary>
    private void UpdateTaskbarItemValues(SensorSnapshot s = null)
    {
        if (PageSettings.Visibility != Visibility.Visible) return;
        s ??= _svc.Latest;
        foreach (var kv in _taskbarItemValueTexts)
        {
            if (s == null || !s.Ready) { kv.Value.Text = "—"; continue; }
            kv.Value.Text = BuildTaskbarItemPreview(kv.Key, s);
        }
    }

    private static string BuildTaskbarItemPreview(string key, SensorSnapshot s)
    {
        string T(double? v) => v.HasValue ? $"{v.Value:0}℃" : "--℃";
        string W(double? v) => v.HasValue ? $"{v.Value:0}W" : "--W";
        string L(double? v) => v.HasValue ? $"{Math.Clamp(v.Value, 0, 100):0}%" : "--%";
        string V(double? v) => v.HasValue ? $"{v.Value:0.00}V" : "--V";
        string Mem(double? used, double? total)
        {
            if (!used.HasValue || !total.HasValue || total.Value <= 0) return "--/--G";
            long u = (long)Math.Round(used.Value, MidpointRounding.AwayFromZero);
            long t = (long)Math.Ceiling(total.Value - 0.001);
            return $"{u}/{t}G";
        }
        switch (key)
        {
            case "cpu_gpu":
                return $"CPU {T(s.CpuTemp)} {W(s.CpuPower)} / GPU {T(s.GpuTemp)} {W(s.GpuPower)}";
            case "load_volt":
                return $"CPU {L(s.CpuLoad)} {V(s.CpuVoltage)} / GPU {L(s.GpuLoad)} {V(s.GpuVoltage)}";
            case "memory":
                return $"物理 {Mem(s.MemUsedGB, s.MemTotalGB)} / 提交 {Mem(s.MemCommitUsedGB, s.MemCommitLimitGB)}";
            case "disk":
                return $"读 {RateFormat.Compact(s.DiskReadBps ?? 0)} / 写 {RateFormat.Compact(s.DiskWriteBps ?? 0)}";
            case "net":
                return $"↑ {RateFormat.Compact(s.NetUpBps ?? 0)} / ↓ {RateFormat.Compact(s.NetDownBps ?? 0)}";
            case "power_chart":
                int cpuW = s.CpuPower.HasValue ? (int)Math.Round(s.CpuPower.Value, MidpointRounding.AwayFromZero) : 0;
                int gpuW = s.GpuPower.HasValue ? (int)Math.Round(s.GpuPower.Value, MidpointRounding.AwayFromZero) : 0;
                return (s.CpuPower.HasValue || s.GpuPower.HasValue) ? $"C+G {cpuW + gpuW}W" : "C+G --W";
            case "mb_temp": return T(s.MbSystemTemp);
            case "cpu_socket_temp": return T(s.CpuSocketTemp);
            case "vrm_temp": return T(s.VrmTemp);
            case "pch_temp": return T(s.PchTemp);
            case "mem_temp": return T(s.MemTemp);
            case "ssd_temp": return T(s.DiskMaxTemp);
            case "vram":
                if (!s.GpuVramUsedMb.HasValue || !s.GpuVramTotalMb.HasValue || s.GpuVramTotalMb.Value <= 0) return "--/--G";
                return $"{s.GpuVramUsedMb.Value / 1024.0:0.#}/{s.GpuVramTotalMb.Value / 1024.0:0.#}G";
            default:
                return "—";
        }
    }

    private static void StyleToggle(Button b, bool on)
    {
        b.Content = on ? "开" : "关";
        b.Background = on ? UiPalette.AccentSoft : UiPalette.DimBg;
        b.Foreground = on ? UiPalette.Accent : UiPalette.Dim;
    }

    private void BtnSetBack_Click(object sender, RoutedEventArgs e)
    {
        ShowPage(null);
        RefreshFromLatest(true);
    }

    private void SetHover_Click(object sender, RoutedEventArgs e)
    {
        _cfg.HoverOpen = !_cfg.HoverOpen;
        _save();
        SyncSettingsUi();
    }

    private void SetDblClickStrip_Click(object sender, RoutedEventArgs e)
    {
        _cfg.DoubleClickStripOpen = !_cfg.DoubleClickStripOpen;
        _save();
        SyncSettingsUi();
    }

    private void SetPeriph_Click(object sender, RoutedEventArgs e)
    {
        _cfg.ShowPeripheralCard = !_cfg.ShowPeripheralCard;
        _save();
        SyncSettingsUi();
        UpdatePeripheralUi(true);
        ScheduleReposition();
    }

    private void SetFullDash_Click(object sender, RoutedEventArgs e)
    {
        _cfg.FullscreenDashboard = !_cfg.FullscreenDashboard;
        _save();
        SyncSettingsUi();
        try { SetDashboard(_cfg.FullscreenDashboard); } catch { }
    }

    private void SetDashboard(bool on)
    {
        if (on)
        {
            try
            {
                _fps ??= new FpsService();
                if (_dashboard == null)
                {
                    _dashboard = new DashboardWindow(_svc, _fps, _cfg, _save, () =>
                    {
                        _cfg.FullscreenDashboard = false;
                        _save();
                        try { _fps?.SetEnabled(false); } catch { }
                        _dashboard?.HideDashboard();
                        SyncSettingsUi();
                    });
                    _dashboard.SetOpacity(_cfg.DashboardOpacity);
                }
                _dashboard.ShowDashboard();
                _fps.SetEnabled(true);
            }
            catch { }
        }
        else
        {
            try { _fps?.SetEnabled(false); } catch { }
            try { _dashboard?.HideDashboard(); } catch { }
        }
    }

    private void UpdatePeripheralUi(bool force = false)
    {
        if (!force && _periph != null)
        {
            try { if (_periph.Current?.Time == _lastPeriphUiTime) return; } catch { }
        }
        bool showCard = _cfg?.ShowPeripheralCard ?? true;
        if (PeriphCard != null)
            PeriphCard.Visibility = showCard ? Visibility.Visible : Visibility.Collapsed;
        if (!showCard)
        {
            try { _lastPeriphUiTime = _periph?.Current?.Time ?? _lastPeriphUiTime; } catch { }
            return;
        }
        if (_periph == null) return;
        PeripheralSnapshot p;
        try { p = _periph.Current; } catch { return; }
        if (p == null) return;
        _lastPeriphUiTime = p.Time;

        TxtPeriphSummary.Text = p.Summary;
        PeriphList.Children.Clear();
        if (p.Devices == null || p.Devices.Count == 0) return;

        _cfg.PeripheralOverrides ??= new();
        Brush subBrush = new SolidColorBrush(Color.FromRgb(0x87, 0x95, 0xA8));
        Brush dimBrush = new SolidColorBrush(Color.FromRgb(0x5D, 0x6B, 0x7E));
        Brush nameBrush = new SolidColorBrush(Color.FromRgb(0xE9, 0xEE, 0xF6));
        foreach (var d in p.Devices)
        {
            PeripheralOverride ov = null;
            if (!string.IsNullOrEmpty(d.Key)) _cfg.PeripheralOverrides.TryGetValue(d.Key, out ov);
            string dispName = ov != null && !string.IsNullOrWhiteSpace(ov.Name) ? ov.Name.Trim() : (string.IsNullOrWhiteSpace(d.Name) ? "外设" : d.Name);
            string dispKind = ov != null && !string.IsNullOrWhiteSpace(ov.Kind) ? ov.Kind.Trim() : (string.IsNullOrWhiteSpace(d.Kind) ? "其他" : d.Kind);
            if (dispKind == "外设") dispKind = "其他";
            string dispConn = ov != null && !string.IsNullOrWhiteSpace(ov.Connection) ? ov.Connection.Trim() : (d.Connection ?? "");
            bool customized = ov != null &&
                ((!string.IsNullOrWhiteSpace(ov.Name) && !string.Equals(ov.Name.Trim(), d.Name, StringComparison.Ordinal)) ||
                 (!string.IsNullOrWhiteSpace(ov.Kind) && !string.Equals(ov.Kind.Trim(), d.Kind, StringComparison.Ordinal)) ||
                 (!string.IsNullOrWhiteSpace(ov.Connection) && !string.Equals(ov.Connection.Trim(), d.Connection, StringComparison.Ordinal)));

            string tip = $"{dispName} · {dispKind} · {dispConn} · {d.BatteryText}";
            if (customized) tip += $"\n自动识别：{d.Name} · {d.Kind} · {d.Connection}";
            var row = new Grid { Height = 24, ToolTip = tip };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });

            var kindPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            kindPanel.Children.Add(CreatePeripheralKindIcon(dispKind));
            var kind = new TextBlock
            {
                Text = dispKind,
                FontSize = 9.5,
                Foreground = dimBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            kindPanel.Children.Add(kind);
            Grid.SetColumn(kindPanel, 0);
            row.Children.Add(kindPanel);

            var name = new TextBlock
            {
                Text = dispName,
                FontSize = 11,
                Foreground = nameBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 4, 0)
            };
            Grid.SetColumn(name, 1);
            row.Children.Add(name);

            Brush connBrush = dispConn switch
            {
                "2.4G" => new SolidColorBrush(Color.FromRgb(0x57, 0xA9, 0xFF)),
                "蓝牙" => new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7)),
                "无线" => new SolidColorBrush(Color.FromRgb(0x3D, 0xDC, 0x97)),
                _ => subBrush
            };
            var conn = new TextBlock
            {
                Text = dispConn,
                FontSize = 10,
                Foreground = connBrush,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 0, 4, 0)
            };
            Grid.SetColumn(conn, 2);
            row.Children.Add(conn);

            Brush batBrush = nameBrush;
            if (d.Charging) batBrush = new SolidColorBrush(Color.FromRgb(0x3D, 0xDC, 0x97));
            else if (d.Battery.HasValue && d.Battery.Value <= 20) batBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x6B));
            else if (d.Battery.HasValue && d.Battery.Value <= 40) batBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xD1, 0x66));
            var bat = new TextBlock
            {
                Text = d.BatteryText ?? "—",
                FontSize = 10.5,
                FontWeight = d.Battery.HasValue ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = batBrush,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(bat, 3);
            row.Children.Add(bat);

            var edit = new Button
            {
                Content = "\uE70F",
                Style = (Style)FindResource("IconBtn"),
                Width = 22,
                Height = 22,
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                Tag = d,
                ToolTip = "编辑外设（名称 / 类型 / 连接方式）"
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(edit, "BtnPeriphEdit");
            edit.Click += PeriphEdit_Click;
            Grid.SetColumn(edit, 4);
            row.Children.Add(edit);

            PeriphList.Children.Add(row);
        }
    }

    private void PeriphEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not PeripheralInfo d) return;
        string key = d.Key ?? "";
        _cfg.PeripheralOverrides ??= new();
        _cfg.PeripheralOverrides.TryGetValue(key, out var ov);
        var dlg = new PeripheralEditDialog(d, ov) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (dlg.RestoreDefaultRequested)
        {
            _cfg.PeripheralOverrides.Remove(key);
        }
        else
        {
            string newName = (dlg.EditedName ?? "").Trim();
            string newKind = (dlg.EditedKind ?? "").Trim();
            string newConn = (dlg.EditedConnection ?? "").Trim();
            bool sameAsAuto =
                (newName.Length == 0 || string.Equals(newName, d.Name, StringComparison.Ordinal)) &&
                (newKind.Length == 0 || string.Equals(newKind, d.Kind, StringComparison.Ordinal)) &&
                (newConn.Length == 0 || string.Equals(newConn, d.Connection, StringComparison.Ordinal));
            if (sameAsAuto) _cfg.PeripheralOverrides.Remove(key);
            else
            {
                _cfg.PeripheralOverrides[key] = new PeripheralOverride
                {
                    Name = newName.Length == 0 || string.Equals(newName, d.Name, StringComparison.Ordinal) ? "" : newName,
                    Kind = newKind.Length == 0 || string.Equals(newKind, d.Kind, StringComparison.Ordinal) ? "" : newKind,
                    Connection = newConn.Length == 0 || string.Equals(newConn, d.Connection, StringComparison.Ordinal) ? "" : newConn
                };
            }
        }
        _save();
        UpdatePeripheralUi(true);
        ScheduleReposition();
    }

    private static FrameworkElement CreatePeripheralKindIcon(string kind)
    {
        string k = kind ?? "";
        Brush iconBrush = new SolidColorBrush(Color.FromRgb(0x87, 0x97, 0xAD));
        var canvas = new Canvas { Width = 16, Height = 16, SnapsToDevicePixels = true };
        if (k == "键盘")
        {
            var body = new System.Windows.Shapes.Rectangle
            {
                Width = 14.4, Height = 10.6, RadiusX = 2.2, RadiusY = 2.2,
                Stroke = iconBrush, StrokeThickness = 1.1
            };
            Canvas.SetLeft(body, 0.8); Canvas.SetTop(body, 2.7); canvas.Children.Add(body);
            for (int row = 0; row < 2; row++)
            for (int col = 0; col < 4; col++)
            {
                var key = new System.Windows.Shapes.Rectangle
                {
                    Width = 1.55, Height = 1.55, RadiusX = 0.45, RadiusY = 0.45, Fill = iconBrush
                };
                Canvas.SetLeft(key, 3.7 + col * 2.45);
                Canvas.SetTop(key, 5.3 + row * 2.2);
                canvas.Children.Add(key);
            }
            var space = new System.Windows.Shapes.Rectangle
            {
                Width = 5.8, Height = 1.45, RadiusX = 0.45, RadiusY = 0.45, Fill = iconBrush
            };
            Canvas.SetLeft(space, 5.1); Canvas.SetTop(space, 9.9); canvas.Children.Add(space);
        }
        else if (k == "鼠标")
        {
            var body = new System.Windows.Shapes.Rectangle
            {
                Width = 8.4, Height = 13.2, RadiusX = 4.2, RadiusY = 4.2,
                Stroke = iconBrush, StrokeThickness = 1.15
            };
            Canvas.SetLeft(body, 3.8); Canvas.SetTop(body, 1.4); canvas.Children.Add(body);
            var wheel = new System.Windows.Shapes.Rectangle
            {
                Width = 1.6, Height = 3.3, RadiusX = 0.8, RadiusY = 0.8, Fill = iconBrush
            };
            Canvas.SetLeft(wheel, 7.2); Canvas.SetTop(wheel, 3.7); canvas.Children.Add(wheel);
            var mid = new System.Windows.Shapes.Rectangle
            {
                Width = 5.2, Height = 0.9, RadiusX = 0.4, RadiusY = 0.4, Fill = iconBrush, Opacity = 0.75
            };
            Canvas.SetLeft(mid, 5.4); Canvas.SetTop(mid, 8.7); canvas.Children.Add(mid);
        }
        else if (k == "麦克风")
        {
            var capsule = new System.Windows.Shapes.Rectangle
            {
                Width = 5.6, Height = 8.4, RadiusX = 2.8, RadiusY = 2.8,
                Stroke = iconBrush, StrokeThickness = 1.15
            };
            Canvas.SetLeft(capsule, 5.2); Canvas.SetTop(capsule, 1.3); canvas.Children.Add(capsule);
            var cradle = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M3.5,7.2 L3.5,7.9 A4.5,4.5 0 0 0 12.5,7.9 L12.5,7.2"),
                Stroke = iconBrush,
                StrokeThickness = 1.2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
            canvas.Children.Add(cradle);
            var stem = new System.Windows.Shapes.Line
            {
                X1 = 8, Y1 = 12.3, X2 = 8, Y2 = 14.5,
                Stroke = iconBrush, StrokeThickness = 1.2,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
            canvas.Children.Add(stem);
            var baseLine = new System.Windows.Shapes.Line
            {
                X1 = 5.0, Y1 = 14.5, X2 = 11.0, Y2 = 14.5,
                Stroke = iconBrush, StrokeThickness = 1.2,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
            canvas.Children.Add(baseLine);
        }
        else if (k == "音频")
        {
            var band = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M3.1,8.9 L3.1,7.9 A4.9,4.9 0 0 1 12.9,7.9 L12.9,8.9"),
                Stroke = iconBrush,
                StrokeThickness = 1.25,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
            canvas.Children.Add(band);
            var cupL = new System.Windows.Shapes.Rectangle
            {
                Width = 3.1, Height = 5.8, RadiusX = 1.45, RadiusY = 1.45, Fill = iconBrush
            };
            Canvas.SetLeft(cupL, 1.1); Canvas.SetTop(cupL, 8.1); canvas.Children.Add(cupL);
            var cupR = new System.Windows.Shapes.Rectangle
            {
                Width = 3.1, Height = 5.8, RadiusX = 1.45, RadiusY = 1.45, Fill = iconBrush
            };
            Canvas.SetLeft(cupR, 11.8); Canvas.SetTop(cupR, 8.1); canvas.Children.Add(cupR);
        }
        else
        {
            var dot = new System.Windows.Shapes.Ellipse { Width = 5, Height = 5, Fill = iconBrush };
            Canvas.SetLeft(dot, 5.5); Canvas.SetTop(dot, 5.5); canvas.Children.Add(dot);
        }
        return new Viewbox
        {
            Width = 14, Height = 14, Child = canvas,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
            IsHitTestVisible = false
        };
    }

    private void SetStrip_Click(object sender, RoutedEventArgs e)
    {
        _cfg.ShowTaskbarStrip = !_cfg.ShowTaskbarStrip;
        _save();
        SyncSettingsUi();
        Strip?.ApplyVisibility();
        ScheduleReposition();
        RefreshFromLatest(true);
    }

    private void SetAlarm_Click(object sender, RoutedEventArgs e)
    {
        _cfg.AlarmEnabled = !_cfg.AlarmEnabled;
        _save();
        _svc.Kick();
        SyncSettingsUi();
    }

    private void SetCsv_Click(object sender, RoutedEventArgs e)
    {
        _cfg.LogCsv = !_cfg.LogCsv;
        _save();
        SyncSettingsUi();
    }

    
    private void SetAutoStart_Click(object sender, RoutedEventArgs e)
    {
        bool cur = Autostart.IsEnabled();
        bool ok = Autostart.SetEnabled(!cur);
        if (!ok) Notify?.Invoke("HubSMX 开机自启", "设置开机自启失败，请确认程序以管理员身份运行。");
        else Notify?.Invoke("HubSMX 开机自启", !cur ? "已开启：登录 Windows 后自动在托盘运行。" : "已关闭开机自启。");
        SyncSettingsUi();
    }

    private void SetPoll_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tag && int.TryParse(tag, out int ms))
        {
            _cfg.PollMs = ms;
            _save();
            _svc.Kick();
            SyncSettingsUi();
            RefreshFromLatest(true);
        }
    }

    private void SetTrayPromote_Click(object sender, RoutedEventArgs e)
    {
        bool want = !_cfg.TrayPromoted;
        bool ok = TrayPromoter.SetPromoted(Environment.ProcessPath ?? "", want);
        if (want && !ok)
        {
            Notify?.Invoke("HubSMX 托盘常显", "还没找到任务栏图标记录：请先点开一次右下角任务栏的 ^ 溢出面板，再回来打开这个开关。");
        }
        else
        {
            _cfg.TrayPromoted = want;
            _save();
            Notify?.Invoke("HubSMX 托盘常显", want ? "已设为常显。若图标没立刻出现，重启资源管理器或重新登录后生效。" : "已恢复默认（收进 ^ 溢出面板）。");
        }
        SyncSettingsUi();
    }

    // ---------- 曲线编辑页 ----------

    private static readonly (string Key, string Label, double[] Values)[] TuneDefs =
    {
        ("hyst", "迟滞", new double[] { 0, 1, 2, 3, 5 }),
        ("resp", "响应", new double[] { 0, 1, 2, 3, 5, 8 }),
        ("step", "步进", new double[] { 0, 5, 10, 20, 40 }),
        ("start", "起转", new double[] { 0, 30, 40, 50, 60, 80 }),
        ("stop", "停转", new double[] { 0, 10, 15, 20, 25, 30, 40 }),
        ("min", "最低", new double[] { 0, 20, 25, 30, 35, 40, 50 }),
        ("avoid", "回避", null)
    };

    private static readonly (double Lo, double Hi)[] AvoidBands =
    {
        (0, 0), (35, 40), (40, 45), (45, 50), (50, 55), (55, 60), (60, 65)
    };

    private static double GetTune(ChannelConfig cc, string key)
    {
        switch (key)
        {
            case "hyst": return cc.Hysteresis;
            case "resp": return cc.ResponseSec;
            case "step": return cc.StepPct;
            case "start": return cc.StartPct;
            case "stop": return cc.StopPct;
            case "min": return cc.MinPct;
            default: return cc.AvoidLo;
        }
    }

    private static void SetTune(ChannelConfig cc, string key, double v)
    {
        switch (key)
        {
            case "hyst": cc.Hysteresis = v; break;
            case "resp": cc.ResponseSec = v; break;
            case "step": cc.StepPct = v; break;
            case "start": cc.StartPct = v; break;
            case "stop": cc.StopPct = v; break;
            case "min": cc.MinPct = v; break;
        }
    }

    private static string TuneLabel(ChannelConfig cc, string key)
    {
        switch (key)
        {
            case "hyst": return $"迟滞 {cc.Hysteresis:0}℃";
            case "resp": return $"响应 {cc.ResponseSec:0}s";
            case "step": return cc.StepPct <= 0.5 || cc.StepPct >= 99.5 ? "步进 不限" : $"步进 {cc.StepPct:0}%";
            case "start": return cc.StartPct <= 0.5 ? "起转 关" : $"起转 {cc.StartPct:0}%";
            case "stop": return cc.StopPct <= 0.5 ? "停转 关" : $"停转 {cc.StopPct:0}%";
            case "min": return cc.MinPct <= 0.5 ? "最低 关" : $"最低 {cc.MinPct:0}%";
            case "avoid": return cc.AvoidHi > cc.AvoidLo + 0.4 && cc.AvoidHi > 0.5 ? $"回避 {cc.AvoidLo:0}-{cc.AvoidHi:0}%" : "回避 关";
            default: return "";
        }
    }

    private void SyncCurveSelection(ChannelUi ui)
    {
        if (ui?.Graph == null) return;
        _syncingCurveEdit = true;
        try
        {
            int idx = ui.Graph.SelectedIndex;
            bool has = idx >= 0 && idx < ui.Graph.Points.Count;
            ui.EdT.IsEnabled = has;
            ui.EdP.IsEnabled = has;
            ui.BtnDel.IsEnabled = has && ui.Graph.Points.Count > 2;
            ui.BtnDel.Opacity = ui.BtnDel.IsEnabled ? 1 : 0.45;
            if (has)
            {
                var p = ui.Graph.Points[idx];
                ui.EdT.Text = p.T.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
                ui.EdP.Text = p.P.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
            }
            else
            {
                ui.EdT.Text = "";
                ui.EdP.Text = "";
            }
        }
        finally { _syncingCurveEdit = false; }
    }

    private void CommitCurveEdit(string id, ChannelUi ui, bool isTemp)
    {
        if (_syncingCurveEdit || ui?.Graph == null) return;
        int idx = ui.Graph.SelectedIndex;
        if (idx < 0 || idx >= ui.Graph.Points.Count) return;
        var tb = isTemp ? ui.EdT : ui.EdP;
        if (!double.TryParse(tb.Text.Trim().Replace("，", ".").Replace(",", "."), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v))
        {
            SyncCurveSelection(ui);
            return;
        }
        bool changed = isTemp ? ui.Graph.SetSelectedValue(v, null) : ui.Graph.SetSelectedValue(null, v);
        if (changed)
        {
            _svc.ResetCurveState(id);
        }
        SyncCurveSelection(ui);
    }

    private void OnCurveDragged(string id, ChannelUi ui)
    {
        var cc = _svc.GetConfig(id);
        cc.Mode = FanMode.Curve;
        // CurveGraph 改的就是 cc.Points 里的点：拖动/加点/删点/输入后立即生效、立即保存
        _svc.ResetCurveState(id);
        _cfg.ActivePreset = "";
        UpdateCurveLive(ui, cc);
        SyncCurveSelection(ui);
        foreach (var kv in _presetButtons) SetChipActive(kv.Value, kv.Key == _cfg.ActivePreset);
        _save();
        _svc.Kick();
    }

    private void OnCurveSourceChanged(string id, string key)
    {
        var cc = _svc.GetConfig(id);
        cc.TempSource = key;
        cc.Mode = FanMode.Curve;
        _svc.ResetCurveState(id);
        _cfg.ActivePreset = "";
        _save();
        _svc.Kick();
        RefreshFromLatest(true);
    }

    private void OnCurveTemplateClicked(string id, ChannelUi ui, string key)
    {
        var cc = _svc.GetConfig(id);
        cc.Points = CurvePresets.Get(key);
        cc.Mode = FanMode.Curve;
        _svc.ResetCurveState(id);
        _cfg.ActivePreset = "";
        ui.Graph.Points = cc.Points;
        ui.Graph.SelectedIndex = -1;
        ui.Graph.InvalidateVisual();
        UpdateCurveLive(ui, cc);
        SyncCurveSelection(ui);
        foreach (var kv in _presetButtons) SetChipActive(kv.Value, kv.Key == _cfg.ActivePreset);
        _save();
        _svc.Kick();
    }

    private void UpdateCurveLive(ChannelUi ui, ChannelConfig cc)
    {
        if (ui?.Graph == null || cc == null) return;
        var pts = cc.Points ?? CurvePresets.Get("balanced");
        if (!ReferenceEquals(ui.Graph.Points, pts))
        {
            ui.Graph.Points = pts;
            ui.Graph.InvalidateVisual();
        }
        var s = _svc.Latest;
        double? t = s != null && cc.TempSource != null && s.TempsByKey.TryGetValue(cc.TempSource, out var tv) ? tv : null;
        double? pwm = t.HasValue ? Math.Clamp(Math.Round(CurveMath.Eval(pts, t.Value)), 0, 100) : null;
        ui.Graph.LiveTemp = t;
        ui.Graph.LivePwm = pwm;
        ui.Graph.InvalidateVisual();
        var curV = s?.Channels?.FirstOrDefault(c => c.Id == ui.Id);
        foreach (var kv in ui.SrcButtons)
        {
            bool allowed = curV == null || TempSources.AllowedForKind(curV.Kind, kv.Key);
            kv.Value.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;
            if (allowed) SetChipActive(kv.Value, kv.Key == cc.TempSource);
        }
        ui.TxtCurveLive.Text = t.HasValue
            ? $"当前 {TempSources.Label(cc.TempSource)} {t.Value:0}℃ → 目标占空比 {pwm:0}%（实时生效）"
            : "等待温度数据…拖动圆点：横轴 30–95℃，纵轴 0–100%";
    }

    // ---------- 面板高度拖拽 ----------

    private void ApplyManualHeight(double h)
    {
        var wa = GetPrimaryWorkAreaDip();
        double minH = 300, maxH = Math.Max(minH, wa.Height - 16);
        SizeToContent = SizeToContent.Manual;
        MaxHeight = maxH;
        Height = Math.Clamp(h, minH, maxH);
        ScrollFans.MaxHeight = double.PositiveInfinity;
        ScrollSettings.MaxHeight = double.PositiveInfinity;
    }

    private void ResetAutoHeight()
    {
        _cfg.WindowHeight = 0;
        _save();
        SizeToContent = SizeToContent.Height;
        try { UpdateHeightLimits(); } catch { }
        ScrollFans.MaxHeight = 560;
        ScrollSettings.MaxHeight = double.PositiveInfinity;
        ScheduleReposition();
    }

    private void ResizeStrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount >= 2)
        {
            ResetAutoHeight();
            e.Handled = true;
            return;
        }
        if (!(sender is UIElement el)) return;
        _resizing = true;
        _resizeStartMouse = System.Windows.Forms.Control.MousePosition;
        _resizeStartHeight = ActualHeight;
        _resizeBottom = Top + ActualHeight;
        el.CaptureMouse();
        e.Handled = true;
    }

    private void ResizeStrip_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_resizing) return;
        var p = System.Windows.Forms.Control.MousePosition;
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleY;
        if (dpi <= 0) dpi = 1;
        double dy = (p.Y - _resizeStartMouse.Y) / dpi;   // 向下拖为正
        var wa = GetPrimaryWorkAreaDip();
        double minH = 300, maxH = Math.Max(minH, _resizeBottom - (wa.Top + 8));
        double h = Math.Clamp(_resizeStartHeight - dy, minH, maxH); // 向上拖（dy<0）→ 变高，底边保持贴住任务栏
        if (SizeToContent != SizeToContent.Manual) SizeToContent = SizeToContent.Manual;
        ScrollFans.MaxHeight = double.PositiveInfinity;
        ScrollSettings.MaxHeight = double.PositiveInfinity;
        MaxHeight = Math.Max(minH, wa.Height - 16);
        Height = h;
        Top = _resizeBottom - h;
        _lastInside = DateTime.Now;
    }

    private void ResizeStrip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        EndResize(sender as UIElement);
        e.Handled = true;
    }

    private void ResizeStrip_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_resizing) EndResize(null);
    }

    private void EndResize(UIElement el)
    {
        if (!_resizing) return;
        _resizing = false;
        try { el?.ReleaseMouseCapture(); } catch { }
        _cfg.WindowHeight = Math.Round(ActualHeight);
        _save();
        if (!_userMoved) PositionNearTray();
    }
}
