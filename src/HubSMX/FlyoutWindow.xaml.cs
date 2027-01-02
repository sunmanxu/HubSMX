using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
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
        public string FanTabStyleKey = "";
        public readonly Dictionary<string, Button> FanTabButtons = new();
        public Button BtnFanEdit;
        public StackPanel CurvePanel;
        public CurveGraph Graph;
        public TextBlock TxtCurveLive, TxtGlobalTemps;
        public TextBox EdT, EdP;
        public Button BtnDel, BtnSavePreset, BtnGlobal, BtnFanProtect;
        public readonly Dictionary<string, Button> SrcButtons = new();
    }

    private const string GlobalFanId = FanService.GlobalScope;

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
    private readonly Dictionary<string, Button> _dashboardItemButtons = new();
    private readonly Dictionary<string, TextBlock> _dashboardItemValueTexts = new();
    private bool _taskbarItemsExpanded;
    private bool _dashboardItemsExpanded;
    private ChannelUi _fanUi;
    private string _selectedFanId = "";
    private bool _fanEditing;
        private readonly Dictionary<string, Button> _presetButtons = new();
    private readonly Dictionary<string, Button> _powerButtons = new();
    private string _activePowerKey = "";
    private readonly DispatcherTimer _gpuPowerApplyTimer = new() { Interval = TimeSpan.FromMilliseconds(280) };
    private int _gpuPowerMin = -55, _gpuPowerMax = 9, _gpuPowerCur = -42;
    private bool _gpuPowerRawIsPercent;
    private double _gpuPowerRawMin = 100, _gpuPowerRawMax = 240, _gpuPowerRawDefault = 220;
    private bool _gpuPowerReady;
    private bool _gpuPowerApplying;
    private bool _gpuPowerQuerying;
    private DateTime _lastGpuPowerSyncUtc = DateTime.MinValue;
    private readonly Dictionary<string, Button> _chartButtons = new();
    private readonly Dictionary<int, Button> _chartRangeButtons = new();
    private string _chartMode = "power";
    private int _chartMinutes = 10;
    private DateTime? _pinnedRankTimeUtc;
    private string _pinnedRankLabel;
    private readonly Grid[] _rankRows = new Grid[5];
    private readonly Border[] _rankBadges = new Border[5];
    private readonly TextBlock[] _rankNumbers = new TextBlock[5];
    private readonly TextBlock[] _rankNames = new TextBlock[5];
    private readonly TextBlock[] _rankValues = new TextBlock[5];
    private string _perfRankMetric = "cpu";
    private readonly Grid[] _perfRankRows = new Grid[5];
    private readonly Border[] _perfRankBadges = new Border[5];
    private readonly TextBlock[] _perfRankNumbers = new TextBlock[5];
    private readonly TextBlock[] _perfRankNames = new TextBlock[5];
    private readonly TextBlock[] _perfRankValues = new TextBlock[5];
    private readonly List<(Border Root, TextBlock Name, TextBlock Temp, TextBlock Info)> _diskHealthRows = new();
    private string _lastHwClipboardText = "";
    private bool _isInside;
    private DateTime _lastInside = DateTime.MinValue;
    private DateTime _lastTrayHover = DateTime.MinValue;
    private bool _reallyClose;
    private bool _userMoved;
    private bool _freeMove;
    private DateTime _graceUntil = DateTime.MinValue;
    private bool _resizing;
    private System.Drawing.Point _resizeStartMouse;
    private double _resizeStartHeight, _resizeBottom;
    private bool _syncingCurveEdit;
    private readonly HashSet<string> _hiddenCards = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _cardOrder = new();
    private static readonly string[] DefaultCardOrder = { "temp", "health", "perf_rank", "disk_health", "chart", "fan", "periph", "net_detail", "power", "gpu_power", "brightness", "hw_info" };
    private bool _revealHidden;
    private Popup _hiddenTip;
    private ContextMenu _cardMenu;
    private ClickOutsideDismiss _hiddenTipDismiss;
    private DispatcherTimer _hiddenTipTimer;
    private string _periphUiSig = "";
    private double _uiLayoutScale = double.NaN;
    private bool _periphEditMode;
    private bool _periphRefreshing;
    private static readonly Brush PeriphSubBrush = UiPalette.Frozen("#8795A8");
    private static readonly Brush PeriphDimBrush = UiPalette.Frozen("#5D6B7E");
    private static readonly Brush PeriphNameBrush = UiPalette.Frozen("#E9EEF6");
    private static readonly Brush PeriphEditRowBrush = UiPalette.Frozen("#172536");
    private static readonly Brush PeriphEditHoverBrush = UiPalette.Frozen("#213A55");
    private static readonly Brush PeriphConn2gBrush = UiPalette.Frozen("#57A9FF");
    private static readonly Brush PeriphConnBtBrush = UiPalette.Frozen("#4FC3F7");
    private static readonly Brush PeriphConnWirelessBrush = UiPalette.Frozen("#3DDC97");
    private static readonly Brush PeriphBatChargeBrush = UiPalette.Frozen("#3DDC97");
    private static readonly Brush PeriphBatLowBrush = UiPalette.Frozen("#FF6B6B");
    private static readonly Brush PeriphBatMidBrush = UiPalette.Frozen("#FFD166");

    // ---- 屏幕亮度（DDC/CI）----
    private BrightnessService _brightness;
    private BrightnessMonitor _brightCur;
    private readonly DispatcherTimer _brightTimer = new() { Interval = TimeSpan.FromMilliseconds(70) };
    private double _brightPendingPercent = -1;
    private DateTime _lastBrightWrite = DateTime.MinValue;
    private DateTime _lastBrightSyncUtc = DateTime.MinValue;
    private DateTime _lastBrightRecoveryUtc = DateTime.MinValue;
    private bool _brightSyncing;
    private bool _brightUiInitialized;
    private bool _brightAll;
    private string _lastDiagReportPath = "";

    // ---- 外设识别 / 全屏悬浮看板 / FPS ----
    private PeripheralService _periph;
    private FpsService _fps;
    private DashboardWindow _dashboard;

    public bool HasVisibleOverlay => IsVisible || (_dashboard != null && _dashboard.IsVisible);
    private DateTime _lastBatterySnapTime = DateTime.MinValue;
    private readonly HashSet<string> _lowBatteryNotified = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _batteryTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private bool _checkingUpdate;
    private string _lastNotifiedUpdateVersion = "";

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
        if (_cfg.HiddenCards != null)
            foreach (string k in _cfg.HiddenCards) if (!string.IsNullOrWhiteSpace(k)) _hiddenCards.Add(k);

        try
        {
            TxtVersion.Text = "v" + UpdateService.CurrentVersion;
        }
        catch { }

        try
        {
            UpdateService.Checked += OnUpdateChecked;
            UpdateService.StateChanged += OnUpdateStateChanged;
            Closed += (_, __) =>
            {
                try { UpdateService.Checked -= OnUpdateChecked; } catch { }
                try { UpdateService.StateChanged -= OnUpdateStateChanged; } catch { }
            };
            UpdateProgressTrack.SizeChanged += (_, __) => UpdateUpdateProgressWidth();
            ApplyDownloadCount(UpdateService.LastResult);
            RefreshUpdateCard();
        }
        catch { }

        var grad = new LinearGradientBrush(Color.FromArgb(64, 87, 169, 255), Color.FromArgb(0, 87, 169, 255), 90);
        grad.Freeze();
        SparkCpu.Fill = grad;
        SparkGpu.Fill = grad;
        SparkCpu.FixedMin = 20; SparkCpu.FixedMax = 105;
        SparkGpu.FixedMin = 20; SparkGpu.FixedMax = 105;

        _presetButtons["quiet"] = BtnPQuiet;
        _presetButtons["low"] = BtnPLow;
        _presetButtons["high"] = BtnPHigh;

        _powerButtons["low"] = BtnPowerLow;
        _powerButtons["restore"] = BtnPowerRestore;
        _powerButtons["ultimate"] = BtnPowerUltimate;

        _chartButtons["power"] = BtnChartPower;
        _chartButtons["voltage"] = BtnChartVolt;
        _chartButtons["disk"] = BtnChartDisk;
        _chartButtons["mem"] = BtnChartMem;
        _chartButtons["temp"] = BtnChartTemp;
        _chartButtons["voltage"] = BtnChartVolt;
        _chartButtons["heart"] = BtnChartHeart;
        _chartButtons["net"] = BtnChartNet;
        _chartRangeButtons[10] = BtnRange10;
        _chartRangeButtons[30] = BtnRange30;
        _chartRangeButtons[60] = BtnRange60;
        _chartMinutes = NormalizeChartMinutes(_cfg.ChartMinutes);
        _chartMode = NormalizeChartMode(_cfg.ChartMode);
        ChartTemp.PointClicked += OnChartPointClicked;
        InitChartRankingUi();
        InitPerfRankingUi();
        ApplyChartRangeUi();
        UpdateChartTabs();
        InitSettingsUi();
        ApplyCardOrderUi();
        ApplyCardVisibilityUi();
        InitBrightnessUi();
        try { InitGpuPowerUi(); } catch { }
        UpdateTitleButtons();

        // 外设识别后台服务；全屏悬浮看板按配置恢复（默认关闭）
        try { _periph = new PeripheralService(); } catch { }
        _batteryTimer.Tick += (_, __) => { try { CheckLowBatteryAlerts(); } catch { } };
        _batteryTimer.Start();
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
            try { CheckLowBatteryAlerts(); } catch { }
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
            // 面板可见期间回读显卡功耗上限，跟随 NVIDIA App / 其它工具的外部修改
            try
            {
                if (IsVisible && _gpuPowerReady && !_gpuPowerApplying && !_gpuPowerQuerying && !SlGpuPower.Dragging &&
                    (DateTime.UtcNow - _lastGpuPowerSyncUtc).TotalMilliseconds >= 2000)
                {
                    _lastGpuPowerSyncUtc = DateTime.UtcNow;
                    _gpuPowerQuerying = true;
                    _ = Task.Run(() =>
                    {
                        GpuPowerInfo info = null;
                        try { info = GpuPowerService.Query(); } catch { }
                        try
                        {
                            Dispatcher.BeginInvoke(new Action(() =>
                            {
                                _gpuPowerQuerying = false;
                                if (!_gpuPowerReady || _gpuPowerApplying || SlGpuPower.Dragging) return;
                                if (info == null || !info.Ok) return;
                                int cur = GpuPowerToDisplayPercent(info, info.Current);
                                cur = Math.Clamp(cur, _gpuPowerMin, _gpuPowerMax);
                                if (cur != _gpuPowerCur)
                                {
                                    _gpuPowerCur = cur;
                                    SlGpuPower.Value = cur;
                                    UpdateGpuPowerTexts(cur);
                                    SlGpuPower.InvalidateVisual();
                                }
                            }));
                        }
                        catch { _gpuPowerQuerying = false; }
                    });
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
            if (!_freeMove) _userMoved = false;
            Opacity = 0;
            // 悬停展开时不要抢焦点：抢焦点会触发 Deactivated 并把系统托盘提示关掉，导致面板被反复收起/弹出
            ShowActivated = activate;
            Show();
            ApplyEffectiveUiScale();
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
        RefreshPowerPlanUi();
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
        CloseHiddenTip();
        try { if (_cardMenu != null && _cardMenu.IsOpen) _cardMenu.IsOpen = false; } catch { }
        _uiTimer.Stop();
        _hideTimer.Stop();
        _fanEditing = false;
        if (!_freeMove) _userMoved = false;
        Hide();
        _trimTimer.Stop();
        _trimTimer.Start();
    }

    public void CloseForExit()
    {
        _reallyClose = true;
        try { _brightTimer.Stop(); } catch { }
        try { _batteryTimer.Stop(); } catch { }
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
        // 卡片右键菜单是独立弹出层，鼠标移入菜单时主窗口会收到 MouseLeave，不能因此自动收起
        if (_cardMenu != null && _cardMenu.IsOpen)
        {
            _lastInside = DateTime.Now;
            return;
        }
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
            ApplyEffectiveUiScale();
            UpdateHeightLimits();
            if (IsVisible)
            {
                UpdateLayout();
                PositionNearTray();
            }
        }
        catch { }
    }

    /// <summary>
    /// 以 2K 屏宽度为基准统一主面板视觉比例：4K/高 DPI 屏不再跟随系统 200% 放大，
    /// 而是用目标比例/系统 DPI 的逆变换，让窗口宽度始终与 2K 时保持同样的屏幕占比。
    /// </summary>
    private void ApplyEffectiveUiScale()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero || Root == null) return;
            double os = 0;
            if (TryGetPrimaryWorkAreaPx(out _, out double primaryScale) && primaryScale >= 0.5)
                os = primaryScale;
            else
                os = WindowDpiScale(hwnd);
            if (os <= 0) os = 1.0;
            double target = UiScale.EffectiveScale();
            double k = Math.Clamp(target / os, 0.35, 1.5);
            bool first = double.IsNaN(_uiLayoutScale);
            if (!first && Math.Abs(k - _uiLayoutScale) < 0.0005)
            {
                // 兜底：如果窗口宽度仍停留在异常的小宽度（例如从 4K 切回 2K 后遗留的 230 DIP），
                // 即使比例系数相同也强制纠正为当前屏幕应有的宽度。
                double expected = 460.0 * k;
                if (double.IsNaN(Width) || Math.Abs(Width - expected) > 0.5)
                {
                    Width = expected;
                    if (IsVisible) UpdateLayout();
                }
                return;
            }
            _uiLayoutScale = k;
            UiScale.SetLayoutScale(Root, k);
            Width = 460.0 * k;
            if (IsVisible) UpdateLayout();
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
            ApplyEffectiveUiScale();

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

            // 主面板固定在主屏，物理尺寸一律按主屏当前 DPI 换算；
            // 切屏瞬间 HWND 的 DPI 可能还是旧值，用它会算出错误的物理宽高。
            double winScale = targetScale;
            if (winScale <= 0) winScale = 1.0;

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
        if (!_freeMove) return;
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            _userMoved = true;
            try { DragMove(); } catch { }
            PositionNearTray(); // 拖拽也只允许停在屏幕工作区内，不允许拖出屏幕
        }
    }

    // ---------- 顶栏按钮 ----------

    private void BtnUnlock_Click(object sender, RoutedEventArgs e)
    {
        _freeMove = !_freeMove;
        _lastInside = DateTime.Now;
        if (_freeMove)
        {
            // 解锁后保留当前位置，刷新/改尺寸时不弹回右下角
            _userMoved = true;
        }
        else
        {
            // 重新锁定：回归原本的右下角（托盘附近）位置
            _userMoved = false;
            PositionNearTray();
        }
        UpdateTitleButtons();
    }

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
        if (_freeMove)
        {
            BtnUnlock.Background = UiPalette.AccentSoft;
            BtnUnlock.Foreground = UiPalette.Accent;
            BtnUnlock.Content = "\uE785";
            BtnUnlock.ToolTip = "已解锁位置 · 拖动顶栏移动，点击重新锁定并回到右下角";
        }
        else
        {
            BtnUnlock.Background = Brushes.Transparent;
            BtnUnlock.Foreground = UiPalette.Sub;
            BtnUnlock.Content = "\uE72E";
            BtnUnlock.ToolTip = "已锁定位置 · 点击解锁后可拖动顶栏移动";
        }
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
        bool hasHiddenChannels = _cfg.HiddenChannels != null && _cfg.HiddenChannels.Count > 0;
        BtnExpand.ToolTip = _cfg.Expanded
            ? "还原（收起已隐藏的风扇接口）"
            : (hasHiddenChannels ? "展开（临时显示已隐藏的风扇接口）" : "展开（显示全部风扇接口）");
        if (_revealHidden)
        {
            BtnEye.Background = UiPalette.AccentSoft;
            BtnEye.Foreground = UiPalette.Accent;
            BtnEye.Content = "\uE890";
            BtnEye.ToolTip = "正在显示被隐藏的卡片 · 右键卡片可取消隐藏；点击关闭后其余隐藏卡片重新隐藏";
        }
        else
        {
            BtnEye.Background = Brushes.Transparent;
            BtnEye.Foreground = UiPalette.Sub;
            BtnEye.Content = "\uED1A";
            BtnEye.ToolTip = "显示被右键隐藏的卡片";
        }
    }

    private void BtnEye_Click(object sender, RoutedEventArgs e)
    {
        _revealHidden = !_revealHidden;
        UpdateTitleButtons();
        ApplyCardVisibilityUi();
        ScheduleReposition();
    }

    private FrameworkElement CardElementFor(string key) => key switch
    {
        "temp" => TempCard,
        "health" => HealthCard,
        "perf_rank" => PerfRankCard,
        "disk_health" => DiskHealthCard,
        "chart" => ChartCard,
        "periph" => PeriphCard,
        "net_detail" => NetDetailCard,
        "power" => PowerCard,
        "gpu_power" => GpuPowerCard,
        "brightness" => BrightnessCard,
        "hw_info" => HwInfoCard,
        _ => null
    };

    private bool IsCardEnabled(string key) => key switch
    {
        "temp" => _cfg.ShowTempCard,
        "health" => _cfg.ShowHealthCard,
        "perf_rank" => _cfg.ShowPerfRankCard,
        "disk_health" => _cfg.ShowDiskHealthCard,
        "chart" => _cfg.ShowChartCard,
        "fan" => _cfg.ShowFanCard,
        "periph" => _cfg.ShowPeripheralCard,
        "net_detail" => _cfg.ShowNetDetailCard,
        "power" => _cfg.ShowPowerCard,
        "gpu_power" => _cfg.ShowGpuPowerCard,
        "brightness" => _cfg.ShowBrightnessCard,
        "hw_info" => _cfg.ShowHwInfoCard,
        _ => false
    };

    private bool IsCardVisibleInOrder(string key) => CardShown(key, IsCardEnabled(key));

    private void NormalizeCardOrder()
    {
        var normalized = new List<string>();
        if (_cfg.CardOrder != null)
        {
            foreach (string raw in _cfg.CardOrder)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string key = raw.Trim().ToLowerInvariant();
                if (Array.IndexOf(DefaultCardOrder, key) >= 0 && !normalized.Contains(key)) normalized.Add(key);
            }
        }
        foreach (string key in DefaultCardOrder)
            if (!normalized.Contains(key)) normalized.Add(key);
        _cardOrder.Clear();
        _cardOrder.AddRange(normalized);
        _cfg.CardOrder = new List<string>(_cardOrder);
    }

    private void ApplyCardOrderUi()
    {
        NormalizeCardOrder();
        int row = 0;
        int fanBodyRow = -1;
        foreach (string key in _cardOrder)
        {
            if (key == "fan")
            {
                Grid.SetRow(FanHeader, row);
                Grid.SetRow(ScrollFans, row + 1);
                Grid.SetRow(TxtNoFan, row + 1);
                fanBodyRow = row + 1;
                row += 2;
            }
            else
            {
                var el = CardElementFor(key);
                if (el != null) Grid.SetRow(el, row);
                row++;
            }
        }
        for (int i = 0; i <= 12 && i < MainPanel.RowDefinitions.Count; i++)
            MainPanel.RowDefinitions[i].Height = i == fanBodyRow ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
    }

    private void CommitCardOrder()
    {
        _cfg.CardOrder = new List<string>(_cardOrder);
        _save();
        ApplyCardOrderUi();
        ScheduleReposition();
    }

    private void MoveCardBy(string key, int direction)
    {
        int idx = _cardOrder.IndexOf(key);
        if (idx < 0) return;
        int target = -1;
        if (direction < 0)
        {
            for (int i = idx - 1; i >= 0; i--)
                if (IsCardVisibleInOrder(_cardOrder[i])) { target = i; break; }
        }
        else
        {
            for (int i = idx + 1; i < _cardOrder.Count; i++)
                if (IsCardVisibleInOrder(_cardOrder[i])) { target = i; break; }
        }
        if (target < 0) return;
        (_cardOrder[idx], _cardOrder[target]) = (_cardOrder[target], _cardOrder[idx]);
        CommitCardOrder();
    }

    private void MoveCardToEdge(string key, bool toTop)
    {
        int idx = _cardOrder.IndexOf(key);
        if (idx < 0) return;
        if (toTop)
        {
            int firstVisible = 0;
            while (firstVisible < _cardOrder.Count && !IsCardVisibleInOrder(_cardOrder[firstVisible])) firstVisible++;
            if (firstVisible == idx) return;
            _cardOrder.RemoveAt(idx);
            _cardOrder.Insert(0, key);
        }
        else
        {
            int lastVisible = _cardOrder.Count - 1;
            while (lastVisible >= 0 && !IsCardVisibleInOrder(_cardOrder[lastVisible])) lastVisible--;
            if (lastVisible == idx) return;
            _cardOrder.RemoveAt(idx);
            _cardOrder.Add(key);
        }
        CommitCardOrder();
    }

    private MenuItem BuildCardMenuItem(string glyph, string text, bool enabled, Action onClick, Brush iconBrush = null)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 11.5,
            Foreground = iconBrush ?? UiPalette.Sub,
            VerticalAlignment = VerticalAlignment.Center,
            Width = 18,
            Margin = new Thickness(0, 0, 7, 0)
        });
        header.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        var item = new MenuItem
        {
            Header = header,
            Style = (Style)FindResource("CardMenuItem"),
            IsEnabled = enabled
        };
        item.Click += (_, __) => onClick();
        return item;
    }

    private void Card_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string key) return;
        e.Handled = true;
        string menuKey = key;
        NormalizeCardOrder();
        bool hidden = _hiddenCards.Contains(menuKey);
        var visibleKeys = _cardOrder.Where(IsCardVisibleInOrder).ToList();
        int pos = visibleKeys.IndexOf(menuKey);
        bool canUp = pos > 0;
        bool canDown = pos >= 0 && pos < visibleKeys.Count - 1;
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("CardContextMenu"),
            PlacementTarget = fe,
            Placement = PlacementMode.MousePoint
        };
        menu.Items.Add(BuildCardMenuItem(hidden ? "\uE890" : "\uED1A", hidden ? "取消隐藏此卡片" : "隐藏此卡片", true,
            () => SetCardHidden(menuKey, !_hiddenCards.Contains(menuKey)), hidden ? UiPalette.Ok : UiPalette.Sub));
        menu.Items.Add(new Border
        {
            Height = 1,
            Background = UiPalette.Frozen("#2A3A50"),
            Margin = new Thickness(4, 4, 4, 4)
        });
        menu.Items.Add(BuildCardMenuItem("\uE70E", "上移", canUp, () => MoveCardBy(menuKey, -1)));
        menu.Items.Add(BuildCardMenuItem("\uE70D", "下移", canDown, () => MoveCardBy(menuKey, 1)));
        menu.Items.Add(BuildCardMenuItem("\uE74A", "置顶", canUp, () => MoveCardToEdge(menuKey, true)));
        menu.Items.Add(BuildCardMenuItem("\uE74B", "置底", canDown, () => MoveCardToEdge(menuKey, false)));
        if (_cardMenu != null && _cardMenu.IsOpen) _cardMenu.IsOpen = false;
        _cardMenu = menu;
        ClickOutsideDismiss dismiss = null;
        menu.Opened += (_, __) =>
        {
            try
            {
                dismiss?.Dispose();
                dismiss = new ClickOutsideDismiss(
                    () => (PresentationSource.FromVisual(menu) as HwndSource)?.Handle ?? IntPtr.Zero,
                    () => { try { if (menu.IsOpen) menu.IsOpen = false; } catch { } });
            }
            catch { }
        };
        menu.Closed += (_, __) =>
        {
            try { dismiss?.Dispose(); } catch { }
            dismiss = null;
            if (ReferenceEquals(_cardMenu, menu)) _cardMenu = null;
            _lastInside = DateTime.Now;
        };
        menu.IsOpen = true;
    }

    private void SetCardHidden(string key, bool hide)
    {
        if (hide)
        {
            _hiddenCards.Add(key);
            _cfg.HiddenCards = _hiddenCards.ToList();
            _save();
            ApplyCardVisibilityUi();
            ScheduleReposition();
            ShowHiddenTip();
        }
        else
        {
            if (_hiddenCards.Remove(key))
            {
                _cfg.HiddenCards = _hiddenCards.ToList();
                _save();
                ApplyCardVisibilityUi();
                ScheduleReposition();
            }
        }
    }

    private void ShowHiddenTip()
    {
        if (_hiddenTip == null)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new TextBlock
            {
                Text = "\uED1A",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 10.5,
                Foreground = UiPalette.Accent,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            });
            row.Children.Add(new TextBlock
            {
                Text = "卡片已收起",
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                FontSize = 10.5,
                Foreground = UiPalette.Sub,
                VerticalAlignment = VerticalAlignment.Center
            });
            row.Children.Add(new TextBlock
            {
                Text = " · ",
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                FontSize = 10.5,
                Foreground = UiPalette.Sub,
                VerticalAlignment = VerticalAlignment.Center
            });
            row.Children.Add(new TextBlock
            {
                Text = "点眼睛恢复",
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = UiPalette.Text,
                VerticalAlignment = VerticalAlignment.Center
            });
            var pill = new Border
            {
                Background = UiPalette.Frozen("#141D2B"),
                BorderBrush = UiPalette.Frozen("#33475F"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(9, 5, 10, 5),
                Child = row
            };
            var arrow = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 0,6 L 5,0 L 10,6 Z"),
                Fill = UiPalette.Frozen("#33475F"),
                Width = 10,
                Height = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Stretch = Stretch.None
            };
            var shell = new Grid();
            shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
            shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            shell.Children.Add(arrow);
            Grid.SetRow(pill, 1);
            shell.Children.Add(pill);
            shell.Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Opacity = 0.42, Color = Colors.Black };
            _hiddenTip = new Popup
            {
                PlacementTarget = BtnEye,
                Placement = PlacementMode.Bottom,
                VerticalOffset = 4,
                AllowsTransparency = true,
                StaysOpen = true,
                IsHitTestVisible = false,
                Child = shell
            };
            _hiddenTipTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
            _hiddenTipTimer.Tick += (_, __) =>
            {
                _hiddenTipTimer.Stop();
                CloseHiddenTip();
            };
        }
        if (_hiddenTip.Child is FrameworkElement fe && BtnEye != null)
        {
            fe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double w = fe.DesiredSize.Width;
            double bw = BtnEye.ActualWidth > 0 ? BtnEye.ActualWidth : 28;
            _hiddenTip.HorizontalOffset = (bw - w) / 2.0;
        }
        _hiddenTip.IsOpen = true;
        _hiddenTipTimer.Stop();
        _hiddenTipTimer.Start();
        try
        {
            _hiddenTipDismiss?.Dispose();
            // 气泡本身不接收鼠标，点屏幕任意位置（包括气泡位置）都立即收起
            _hiddenTipDismiss = new ClickOutsideDismiss(null, CloseHiddenTip, anyClick: true);
        }
        catch { }
    }

    private void CloseHiddenTip()
    {
        try { _hiddenTipTimer?.Stop(); } catch { }
        try { _hiddenTipDismiss?.Dispose(); } catch { }
        _hiddenTipDismiss = null;
        try { if (_hiddenTip != null) _hiddenTip.IsOpen = false; } catch { }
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
            if (!string.IsNullOrEmpty(s?.Error))
            {
                StatusDot.Fill = UiPalette.Hot;
                TxtStatus.Text = "传感器读取失败：" + ErrorText.Friendly(s.Error);
                TxtStatus.ToolTip = s.Error;
                LogUtil.WriteErrorDedup("sensor", s.Error);
            }
            else
            {
                TxtStatus.Text = "正在读取传感器…";
                TxtStatus.ToolTip = null;
            }
            return;
        }
        if (!force && ReferenceEquals(s, _lastRenderedSnapshot)) return;
        _lastRenderedSnapshot = s;

        TxtCpuModel.Text = _svc.CpuName ?? "CPU";
        TxtCpuModel.ToolTip = TxtCpuModel.Text;
        TxtGpuModel.Text = _svc.GpuName ?? "GPU";
        TxtGpuModel.ToolTip = TxtGpuModel.Text;
        string gpuPowerModel = _svc.GpuName ?? "";
        TxtGpuPowerModel.Text = gpuPowerModel;
        TxtGpuPowerModel.ToolTip = gpuPowerModel;

        SetTempTile(s.CpuTemp, TxtCpuTemp, SparkCpu, s.CpuTempHistory);
        UpdateTempDiagButton(BtnCpuDiag, TxtCpuTemp, s.CpuTemp.HasValue, s.CpuTempSource, s.CpuTempReason);
        TxtCpuSub.Text = JoinLines(
            s.CpuLoad.HasValue ? $"负载 {s.CpuLoad.Value:0}%" : null,
            s.CpuPower.HasValue ? $"{s.CpuPower.Value:0} W" : null,
            s.CpuClockMhz.HasValue ? $"{s.CpuClockMhz.Value / 1000.0:0.##} GHz" : null);

        SetTempTile(s.GpuTemp, TxtGpuTemp, SparkGpu, s.GpuTempHistory);
        UpdateTempDiagButton(BtnGpuDiag, TxtGpuTemp, s.GpuTemp.HasValue, s.GpuTempSource, s.GpuTempReason);
        TxtGpuSub.Text = JoinLines(
            s.GpuLoad.HasValue ? $"负载 {s.GpuLoad.Value:0}%" : null,
            s.GpuPower.HasValue ? $"{s.GpuPower.Value:0} W" : null,
            s.GpuClockMhz.HasValue ? $"{s.GpuClockMhz.Value / 1000.0:0.##} GHz" : null);
        UpdateDiagSourceInfo(s);
        UpdateBandStatusUi(s);

        // 主面板上的副传感器行已移到设置页“附加参数”区域，可按开关添加到任务栏
        if (PageSettings.Visibility == Visibility.Visible) UpdateTaskbarItemValues(s);

        UpdateChart(s);
        UpdateDetailCards(s);

        var channels = s.Channels ?? new List<ChannelView>();
        bool hasAnyControl = channels.Any(c => c.CanControl);
        bool globalMode = _cfg.GlobalControl;
        if (channels.Count > 0)
        {
            if (globalMode)
            {
                _selectedFanId = GlobalFanId;
            }
            else
            {
                if (_selectedFanId == GlobalFanId) _selectedFanId = "";
                if (string.IsNullOrEmpty(_selectedFanId) || !channels.Any(c => c.Id == _selectedFanId))
                {
                    ChannelView pick = null;
                    if (!string.IsNullOrEmpty(_cfg.SelectedFanId) && _cfg.SelectedFanId != GlobalFanId)
                        pick = channels.FirstOrDefault(c => c.Id == _cfg.SelectedFanId);
                    pick ??= channels.FirstOrDefault(c => c.Kind == "cpu" && c.CanControl)
                        ?? channels.FirstOrDefault(c => c.CanControl)
                        ?? channels[0];
                    _selectedFanId = pick.Id;
                    _cfg.SelectedFanId = pick.Id;
                }
                if (!_fanEditing && !_cfg.Expanded && IsChannelHidden(_selectedFanId))
                {
                    var visibleCh = channels.Where(c => !IsChannelHidden(c.Id)).ToList();
                    var pickVisible = visibleCh.FirstOrDefault(c => c.Kind == "cpu" && c.CanControl)
                        ?? visibleCh.FirstOrDefault(c => c.CanControl)
                        ?? visibleCh.FirstOrDefault();
                    if (pickVisible != null)
                    {
                        _selectedFanId = pickVisible.Id;
                        _cfg.SelectedFanId = pickVisible.Id;
                        _save();
                    }
                    else
                    {
                        _cfg.GlobalControl = true;
                        _cfg.SelectedFanId = GlobalFanId;
                        _svc.SetGlobalControl(true);
                        globalMode = true;
                        _selectedFanId = GlobalFanId;
                        _save();
                    }
                }
            }
            if (_fanUi == null)
            {
                _fanUi = BuildCard(channels);
                FanList.Children.Add(_fanUi.Card);
            }
            ChannelView activeFan = globalMode
                ? BuildGlobalView(channels)
                : (channels.FirstOrDefault(c => c.Id == _selectedFanId) ?? channels[0]);
            UpdateCard(_fanUi, activeFan);
            UpdateFanTabs(_fanUi, channels, globalMode ? null : activeFan);
            _fanUi.Card.Visibility = Visibility.Visible;
        }
        else if (_fanUi != null)
        {
            _fanUi.Card.Visibility = Visibility.Collapsed;
        }
        TxtNoFan.Visibility = CardShown("fan", _cfg.ShowFanCard) && !hasAnyControl ? Visibility.Visible : Visibility.Collapsed;

        string activeScope = _cfg.GlobalControl ? GlobalFanId : _selectedFanId;
        string activePreset = s.BoostActive ? "" : _svc.GetActivePreset(activeScope);
        foreach (var kv in _presetButtons) SetChipActive(kv.Value, kv.Key == activePreset);

        if (!string.IsNullOrEmpty(s.Error))
        {
            StatusDot.Fill = UiPalette.Hot;
            TxtStatus.Text = "传感器异常：" + ErrorText.Friendly(s.Error);
            TxtStatus.ToolTip = s.Error;
            LogUtil.WriteErrorDedup("sensor", s.Error);
        }
        else
        {
            StatusDot.Fill = UiPalette.Ok;
            string st = $"驱动正常 · {_cfg.PollMs / 1000.0:0.#}s 刷新";
                        TxtStatus.Text = st;
            TxtStatus.ToolTip = null;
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
            string mode = NormalizeChartMode(tag);
            if (mode == _chartMode) return;
            _chartMode = mode;
            _pinnedRankTimeUtc = null;
            _pinnedRankLabel = null;
            if (_cfg.ChartMode != mode)
            {
                _cfg.ChartMode = mode;
                _save();
            }
            UpdateChartTabs();
            UpdateChart(_svc.Latest);
        }
    }

    private void UpdateChartTabs()
    {
        foreach (var kv in _chartButtons) SetChipActive(kv.Value, kv.Key == _chartMode);
    }

    private void SetChartLegend(bool showA, string labelA, Brush colorA, bool showB, string labelB, Brush colorB,
        bool showC = false, string labelC = null, Brush colorC = null)
    {
        ChartDotA.Visibility = showA ? Visibility.Visible : Visibility.Collapsed;
        ChartLabelA.Visibility = showA ? Visibility.Visible : Visibility.Collapsed;
        ChartLabelA.Text = labelA ?? "";
        if (colorA != null) ChartDotA.Fill = colorA;
        ChartDotB.Visibility = showB ? Visibility.Visible : Visibility.Collapsed;
        ChartLabelB.Visibility = showB ? Visibility.Visible : Visibility.Collapsed;
        ChartLabelB.Text = labelB ?? "";
        if (colorB != null) ChartDotB.Fill = colorB;
        ChartDotC.Visibility = showC ? Visibility.Visible : Visibility.Collapsed;
        ChartLabelC.Visibility = showC ? Visibility.Visible : Visibility.Collapsed;
        ChartLabelC.Text = labelC ?? "";
        if (colorC != null) ChartDotC.Fill = colorC;
        ChartTemp.LabelA = labelA ?? "";
        ChartTemp.LabelB = labelB ?? "";
        ChartTemp.LabelC = labelC ?? "";
    }

    private static int NormalizeChartMinutes(int m) => m == 30 ? 30 : m == 60 ? 60 : 10;

    private static string NormalizeChartMode(string mode)
    {
        switch ((mode ?? "").Trim().ToLowerInvariant())
        {
            case "temp": return "temp";
            case "power": return "power";
            case "voltage": return "voltage";
            case "heart":
            case "hr": return "heart";
            case "net": return "net";
            case "disk": return "disk";
            case "mem": return "mem";
            default: return "power";
        }
    }

    /// <summary>总功率趋势 = CPU 功率 + GPU 功率（两路不等长时按尾部对齐）。</summary>
    private static double[] CombinePowerTrend(double[] cpu, double[] gpu)
    {
        int cl = cpu?.Length ?? 0, gl = gpu?.Length ?? 0;
        int n = Math.Max(cl, gl);
        if (n <= 0) return Array.Empty<double>();
        var res = new double[n];
        for (int i = 0; i < n; i++)
        {
            int ci = i - (n - cl), gi = i - (n - gl);
            double c = ci >= 0 && cpu != null ? cpu[ci] : 0;
            double g = gi >= 0 && gpu != null ? gpu[gi] : 0;
            res[i] = c + g;
        }
        return res;
    }

    private void ApplyChartRangeUi()
    {
        TxtChartTitle.Text = _chartMinutes == 60 ? "近 1 小时走势" : $"近 {_chartMinutes} 分钟走势";
        foreach (var kv in _chartRangeButtons) SetChipActive(kv.Value, kv.Key == _chartMinutes);
    }

    private void ChartRange_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tag || !int.TryParse(tag, out int m)) return;
        m = NormalizeChartMinutes(m);
        if (m == _chartMinutes) return;
        _chartMinutes = m;
        _pinnedRankTimeUtc = null;
        _pinnedRankLabel = null;
        _cfg.ChartMinutes = m;
        _save();
        ApplyChartRangeUi();
        UpdateChart(_svc.Latest);
    }

    private void OnChartPointClicked(DateTime utc)
    {
        _pinnedRankTimeUtc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        double age = Math.Max(0, (DateTime.UtcNow - _pinnedRankTimeUtc.Value).TotalSeconds);
        int total = (int)Math.Round(age);
        _pinnedRankLabel = total < 2 ? "现在" : total < 60 ? $"{total}秒前" : $"{total / 60}分{total % 60:00}秒前";
        UpdateChartRanking();
    }

    private void UpdateChart(SensorSnapshot s)
    {
        if (s == null) return;
        ChartTemp.HoverProcessA = null;
        ChartTemp.HoverProcessB = null;
        ChartTemp.ShowC = false;
        ChartTemp.Minutes = _chartMinutes;
        ChartTemp.Capacity = Math.Max(200, (int)Math.Round(_chartMinutes * 60.0 * 1000.0 / Math.Max(500, _cfg.PollMs)));
        switch (_chartMode)
        {
            case "power":
                ChartTemp.AutoScale = true;
                ChartTemp.AutoStep = 20;
                ChartTemp.TempTicks = false;
                ChartTemp.ShowB = true;
                ChartTemp.Unit = "W";
                ChartTemp.ColorA = UiPalette.Accent;
                ChartTemp.ColorB = UiPalette.Ok;
                ChartTemp.TickFormatter = v => $"{v:0.#}W";
                ChartTemp.ValueFormatter = v => $"{v:0.0}W";
                ChartTemp.ShowC = true;
                ChartTemp.ColorC = UiPalette.Power;
                ChartTemp.LabelC = "总功率";
                ChartTemp.Set(s.CpuPowerTrend, s.GpuPowerTrend, CombinePowerTrend(s.CpuPowerTrend, s.GpuPowerTrend), s.CpuPowerTimes);
                SetChartLegend(true, "CPU 功率", UiPalette.Accent, true, "GPU 功率", UiPalette.Ok,
                    true, "总功率", UiPalette.Power);
                break;
            case "voltage":
                ChartTemp.AutoScale = true;
                ChartTemp.AutoStep = 0.25;
                ChartTemp.TempTicks = false;
                ChartTemp.ShowB = true;
                ChartTemp.ShowC = false;
                ChartTemp.Unit = "V";
                ChartTemp.ColorA = UiPalette.Accent;
                ChartTemp.ColorB = UiPalette.Ok;
                ChartTemp.TickFormatter = v => $"{v:0.00}V";
                ChartTemp.ValueFormatter = v => $"{v:0.000}V";
                ChartTemp.Set(s.CpuVoltageTrend, s.GpuVoltageTrend, null, s.CpuVoltageTimes);
                SetChartLegend(true, "CPU 电压", UiPalette.Accent, true, "GPU 电压", UiPalette.Ok);
                break;
            case "heart":
                ChartTemp.AutoScale = false;
                ChartTemp.AutoStep = 0;
                ChartTemp.MinY = 40;
                ChartTemp.MaxY = 200;
                ChartTemp.TempTicks = false;
                ChartTemp.ShowB = false;
                ChartTemp.ShowC = false;
                ChartTemp.Unit = "BPM";
                ChartTemp.ColorA = UiPalette.Frozen("#FF6B8B");
                ChartTemp.TickFormatter = v => $"{v:0}";
                ChartTemp.ValueFormatter = v => $"{v:0} BPM";
                ChartTemp.Set(s.HeartRateTrend, null, null, s.HeartRateTimes);
                SetChartLegend(true, "心率", UiPalette.Frozen("#FF6B8B"), false, "", UiPalette.Ok);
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
                ChartTemp.Set(s.NetUpTrend, s.NetDownTrend, null, s.NetUpTimes);
                SetChartLegend(true, "上传", UiPalette.Accent, true, "下载", UiPalette.Ok);
                break;
            case "disk":
                ChartTemp.AutoScale = true;
                ChartTemp.AutoStep = 0;
                ChartTemp.TempTicks = false;
                ChartTemp.ShowB = true;
                ChartTemp.Unit = "B/s";
                ChartTemp.ColorA = UiPalette.Purple;
                ChartTemp.ColorB = UiPalette.Warn;
                ChartTemp.TickFormatter = v => RateFormat.Axis(v);
                ChartTemp.ValueFormatter = v => RateFormat.PerSec(v);
                ChartTemp.Set(s.DiskReadTrend, s.DiskWriteTrend, null, s.DiskReadTimes);
                SetChartLegend(true, "读取", UiPalette.Purple, true, "写入", UiPalette.Warn);
                break;
            case "mem":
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
                ChartTemp.Set(s.MemTrend, null, null, s.MemTimes);
                SetChartLegend(true, "内存占用", UiPalette.Ok, false, "", UiPalette.Ok);
                break;
            case "temp":
            default:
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
                ChartTemp.Set(s.CpuTrend, s.GpuTrend, null, s.CpuTempTimes);
                SetChartLegend(true, "CPU", UiPalette.Accent, true, "GPU", UiPalette.Ok);
                break;
        }
        UpdateChartRanking();
    }

    private void InitChartRankingUi()
    {
        ChartRankList.Children.Clear();
        for (int i = 0; i < 5; i++)
        {
            var row = new Grid
            {
                Height = 17,
                Margin = new Thickness(0, 0, 0, 1),
                Background = Brushes.Transparent
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(21) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var badge = new Border
            {
                Width = 16,
                Height = 14,
                CornerRadius = new CornerRadius(3),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Background = UiPalette.Frozen("#1B2736")
            };
            var num = new TextBlock
            {
                FontSize = 8.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = UiPalette.Dim,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Text = (i + 1).ToString()
            };
            badge.Child = num;
            Grid.SetColumn(badge, 0);
            row.Children.Add(badge);

            var name = new TextBlock
            {
                FontSize = 9.5,
                Foreground = UiPalette.Sub,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 8, 0)
            };
            Grid.SetColumn(name, 1);
            row.Children.Add(name);

            var value = new TextBlock
            {
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = UiPalette.Sub,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            Grid.SetColumn(value, 2);
            row.Children.Add(value);

            _rankRows[i] = row;
            _rankBadges[i] = badge;
            _rankNumbers[i] = num;
            _rankNames[i] = name;
            _rankValues[i] = value;
            ChartRankList.Children.Add(row);
        }
    }

    private void InitPerfRankingUi()
    {
        PerfRankList.Children.Clear();
        for (int i = 0; i < 5; i++)
        {
            var row = new Grid
            {
                Height = 17,
                Margin = new Thickness(0, 0, 0, 1),
                Background = Brushes.Transparent,
                Visibility = Visibility.Collapsed
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(21) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var badge = new Border
            {
                Width = 16, Height = 14, CornerRadius = new CornerRadius(3),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
                Background = UiPalette.Frozen("#1B2736")
            };
            var num = new TextBlock
            {
                FontSize = 8.5, FontWeight = FontWeights.SemiBold, Foreground = UiPalette.Dim,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Text = (i + 1).ToString()
            };
            badge.Child = num;
            Grid.SetColumn(badge, 0);
            row.Children.Add(badge);
            var name = new TextBlock
            {
                FontSize = 9.5, Foreground = UiPalette.Sub, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 8, 0)
            };
            Grid.SetColumn(name, 1);
            row.Children.Add(name);
            var value = new TextBlock
            {
                FontSize = 9.5, FontWeight = FontWeights.SemiBold, Foreground = UiPalette.Sub,
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right
            };
            Grid.SetColumn(value, 2);
            row.Children.Add(value);
            _perfRankRows[i] = row;
            _perfRankBadges[i] = badge;
            _perfRankNumbers[i] = num;
            _perfRankNames[i] = name;
            _perfRankValues[i] = value;
            PerfRankList.Children.Add(row);
        }
    }

    private void PerfRankTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string metric) return;
        _perfRankMetric = metric;
        UpdatePerfRankingCard();
    }

    private void UpdatePerfRankTabs()
    {
        if (BtnPerfCpu == null) return;
        SetChipActive(BtnPerfCpu, _perfRankMetric == "cpu");
        SetChipActive(BtnPerfGpu, _perfRankMetric == "gpu");
        SetChipActive(BtnPerfMem, _perfRankMetric == "mem");
        SetChipActive(BtnPerfDisk, _perfRankMetric == "disk");
        SetChipActive(BtnPerfNet, _perfRankMetric == "net");
        SetChipActive(BtnPerfPower, _perfRankMetric == "power");
    }

    private void UpdatePerfRankingCard()
    {
        try
        {
            UpdatePerfRankTabs();
            var list = _svc?.GetLatestProcessRanking(_perfRankMetric) ?? new List<ProcRankEntry>();
            TxtPerfRankHint.Text = "实时采样 Top5";
            TxtPerfRankEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (list.Count == 0)
            {
                TxtPerfRankEmpty.Text = _perfRankMetric switch
                {
                    "power" => "未读到 CPU / GPU 功耗，暂无估算排行",
                    "net" => "正在采样 TCP 流量（UDP/QUIC 暂不计入）…",
                    "disk" => "当前无明显磁盘读写进程",
                    _ => "正在采样进程数据…"
                };
            }
            Brush valueBrush = _perfRankMetric switch
            {
                "power" => UiPalette.Power,
                "disk" => UiPalette.Purple,
                "mem" => UiPalette.Ok,
                "net" => UiPalette.Warn,
                "gpu" => UiPalette.Ok,
                _ => UiPalette.Accent
            };
            for (int i = 0; i < 5; i++)
            {
                var row = _perfRankRows[i];
                if (row == null) continue;
                if (i >= list.Count)
                {
                    row.Visibility = Visibility.Collapsed;
                    row.ToolTip = null;
                    continue;
                }
                var entry = list[i];
                row.Visibility = Visibility.Visible;
                _perfRankNumbers[i].Text = (i + 1).ToString();
                _perfRankBadges[i].Background = UiPalette.Frozen(i == 0 ? "#3B3016" : i == 1 ? "#28323F" : i == 2 ? "#35271A" : "#1B2736");
                _perfRankNumbers[i].Foreground = UiPalette.Frozen(i == 0 ? "#FFD166" : i == 1 ? "#C9D4E3" : i == 2 ? "#DDA36A" : "#8795A8");
                _perfRankNames[i].Text = entry.Name ?? "";
                _perfRankValues[i].Text = $"{entry.Value:0.0}%";
                _perfRankValues[i].Foreground = valueBrush;
                row.ToolTip = _perfRankMetric switch
                {
                    "cpu" => $"{entry.Name}\n实时 CPU 占用 {entry.Value:0.0}%",
                    "gpu" => $"{entry.Name}\n实时 GPU 占用 {entry.Value:0.0}%",
                    "mem" => $"{entry.Name}\n物理内存 {entry.Value:0.0}% · 约 {entry.Amount:0.0} GB",
                    "disk" => $"{entry.Name}\n磁盘吞吐 {RateFormat.Compact(entry.Amount)} · 占磁盘总吞吐 {entry.Value:0.0}%",
                    "net" => $"{entry.Name}\n上下行合计 {RateFormat.Compact(entry.Amount)} · 占已统计 TCP 流量 {entry.Value:0.0}%",
                    "power" => $"{entry.Name}\n估算功耗 {entry.Amount:0.0} W · 占 CPU+GPU 总功耗 {entry.Value:0.0}%",
                    _ => entry.Name
                };
            }
        }
        catch { }
    }

    private static string FmtTemp(double? v) => v.HasValue ? $"{v.Value:0}℃" : "--℃";
    private static string FmtPct(double? v) => v.HasValue ? $"{Math.Clamp(v.Value, 0, 100):0}%" : "--%";
    private static string FmtWatt(double? v) => v.HasValue ? $"{v.Value:0}W" : "--W";
    private static bool Ge(double? v, double limit) => v.HasValue && v.Value >= limit;

    private void UpdateDetailCards(SensorSnapshot s)
    {
        if (s == null) return;
        try { UpdateHealthCard(s); } catch { }
        try { UpdatePerfRankingCard(); } catch { }
        try { UpdateDiskHealthCard(); } catch { }
        try { UpdateNetDetailCard(s); } catch { }
        try { UpdateHardwareInfoCard(); } catch { }
    }

    private void UpdateHealthCard(SensorSnapshot s)
    {
        TxtHealthSummary.Text =
            $"CPU {FmtTemp(s.CpuTemp)} {FmtPct(s.CpuLoad)} {FmtWatt(s.CpuPower)}   GPU {FmtTemp(s.GpuTemp)} {FmtPct(s.GpuLoad)} {FmtWatt(s.GpuPower)}\n" +
            $"内存 {FmtPct(s.MemUsedPct)} · 显存 {FmtPct(s.GpuVramPct)} · SSD {FmtTemp(s.DiskMaxTemp)}" +
            (s.VrmTemp.HasValue ? $" · VRM {FmtTemp(s.VrmTemp)}" : "");

        var critical = new List<string>();
        var warn = new List<string>();
        if (Ge(s.CpuTemp, 90)) critical.Add("CPU 温度过高");
        else if (Ge(s.CpuTemp, 82)) warn.Add("CPU 温度偏高");
        if (Ge(s.GpuTemp, 88)) critical.Add("GPU 温度过高");
        else if (Ge(s.GpuTemp, 80)) warn.Add("GPU 温度偏高");
        if (Ge(s.VrmTemp, 100)) critical.Add("供电温度过高");
        else if (Ge(s.VrmTemp, 88)) warn.Add("供电温度偏高");
        if (Ge(s.DiskMaxTemp, 70)) critical.Add("SSD 温度过高");
        else if (Ge(s.DiskMaxTemp, 60)) warn.Add("SSD 温度偏高");
        if (Ge(s.CpuLoad, 90)) critical.Add("CPU 满载");
        else if (Ge(s.CpuLoad, 70)) warn.Add("CPU 负载偏高");
        if (Ge(s.GpuLoad, 90)) critical.Add("GPU 满载");
        else if (Ge(s.GpuLoad, 70)) warn.Add("GPU 负载偏高");
        if (Ge(s.MemUsedPct, 92)) critical.Add("内存即将用尽");
        else if (Ge(s.MemUsedPct, 80)) warn.Add("内存占用偏高");

        string badge, bg, fg, hint;
        if (critical.Count > 0)
        {
            badge = "需要关注"; bg = "#3A2020"; fg = "#FF7B7B";
            hint = "需关注：" + string.Join("、", critical.Count > 0 ? critical : warn);
        }
        else if (warn.Count > 0)
        {
            badge = "负载偏高"; bg = "#3B3016"; fg = "#FFD166";
            hint = "偏高：" + string.Join("、", warn);
        }
        else
        {
            badge = "运行平稳"; bg = "#143524"; fg = "#3DDC97";
            hint = "各项指标正常，未发现明显瓶颈";
        }
        if (Ge(s.CpuLoad, 70) && !Ge(s.GpuLoad, 70))
            hint += " · 更可能受 CPU 限制";
        else if (Ge(s.GpuLoad, 70) && !Ge(s.CpuLoad, 70))
            hint += " · 更可能受显卡限制";
        else if (Ge(s.CpuLoad, 70) && Ge(s.GpuLoad, 70))
            hint += " · CPU 与 GPU 均高负载";

        TxtHealthBadge.Text = badge;
        TxtHealthBadge.Foreground = UiPalette.Frozen(fg);
        HealthBadge.Background = UiPalette.Frozen(bg);
        TxtHealthHint.Text = hint;
    }

    private void EnsureDiskHealthRows(int count)
    {
        if (_diskHealthRows.Count == count) return;
        DiskHealthList.Children.Clear();
        _diskHealthRows.Clear();
        for (int i = 0; i < count; i++)
        {
            var root = new Border
            {
                Background = UiPalette.Frozen("#101823"),
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 0, 0, 4)
            };
            var sp = new StackPanel();
            var top = new DockPanel();
            var temp = new TextBlock
            {
                FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = UiPalette.Ok,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(temp, Dock.Right);
            top.Children.Add(temp);
            var name = new TextBlock
            {
                FontSize = 9.5, FontWeight = FontWeights.SemiBold, Foreground = UiPalette.Sub,
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 8, 0)
            };
            top.Children.Add(name);
            var info = new TextBlock
            {
                FontSize = 9, Foreground = UiPalette.Dim, Margin = new Thickness(0, 1, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            sp.Children.Add(top);
            sp.Children.Add(info);
            root.Child = sp;
            DiskHealthList.Children.Add(root);
            _diskHealthRows.Add((root, name, temp, info));
        }
    }

    private void UpdateDiskHealthCard()
    {
        var disks = _svc?.GetStorageHealth() ?? new List<StorageHealthInfo>();
        EnsureDiskHealthRows(disks.Count);
        TxtDiskHealthEmpty.Visibility = disks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        double? maxTemp = null;
        int zeroEErrors = 0;
        for (int i = 0; i < disks.Count; i++)
        {
            var d = disks[i];
            var row = _diskHealthRows[i];
            row.Root.Visibility = Visibility.Visible;
            bool red = d.HasZeroEError;
            if (red) zeroEErrors++;
            // 仅让出现 0E 的这块硬盘信息行变红背景，磁盘卡片本身保持原样
            row.Root.Background = UiPalette.Frozen(red ? "#5C1C22" : "#101823");
            row.Root.BorderBrush = UiPalette.Frozen(red ? "#E5484D" : "#101823");
            row.Name.Text = string.IsNullOrWhiteSpace(d.Name) ? "存储设备" : d.Name;
            row.Name.Foreground = UiPalette.Frozen(red ? "#FFE2E2" : "#8795A8");
            row.Info.Foreground = UiPalette.Frozen(red ? "#FFD0D2" : "#5D6B7E");
            row.Temp.Text = FmtTemp(d.TempC);
            row.Temp.Foreground = red ? UiPalette.Frozen("#FFB8BC") : UiPalette.TempBrush(d.TempC);
            if (d.TempC.HasValue && (!maxTemp.HasValue || d.TempC.Value > maxTemp.Value)) maxTemp = d.TempC;

            var parts = new List<string>();
            if (d.HasZeroEError) parts.Add($"0E {d.Smart0E} 数据完整性错误");
            else if (d.Smart0EKnown) parts.Add("0E 0");
            if (d.LifePct.HasValue) parts.Add($"寿命 {d.LifePct.Value:0}%");
            if (d.UsedSpacePct.HasValue) parts.Add($"已用 {d.UsedSpacePct.Value:0}%");
            if (d.FreeGB.HasValue && d.TotalGB.HasValue && d.TotalGB.Value > 0)
                parts.Add($"{d.FreeGB.Value:0.#}/{d.TotalGB.Value:0.#}G 可用");
            parts.Add($"读 {RateFormat.Compact(d.ReadBps ?? 0)} 写 {RateFormat.Compact(d.WriteBps ?? 0)}");
            row.Info.Text = string.Join(" · ", parts);
            string zeroENote = d.Smart0EKnown
                ? (d.HasZeroEError ? $"0E：{d.Smart0E}（媒体与数据完整性错误）" : "0E：0（正常）")
                : "0E：未读取到";
            row.Root.ToolTip = $"{row.Name.Text}\n温度 {row.Temp.Text} · {zeroENote}\n" + string.Join(" · ", parts);
        }
        TxtDiskHealthSummary.Text = disks.Count > 0
            ? $"{disks.Count} 块盘" + (maxTemp.HasValue ? $" · 最高 {maxTemp.Value:0}℃" : "") + (zeroEErrors > 0 ? $" · {zeroEErrors} 块 0E 异常" : "")
            : "";
    }

    private void UpdateNetDetailCard(SensorSnapshot s)
    {
        var n = NetworkDetailService.Get();
        TxtNetRate.Text = $"↑ {RateFormat.Compact(s.NetUpBps ?? 0)}  ↓ {RateFormat.Compact(s.NetDownBps ?? 0)}";
        string type = string.IsNullOrWhiteSpace(n.ConnectionType) ? "网络" : n.ConnectionType;
        TxtNetType.Text = type;
        string adapter = string.IsNullOrWhiteSpace(n.AdapterDescription) ? n.AdapterName : n.AdapterDescription;
        string line1 = adapter;
        if (!string.IsNullOrWhiteSpace(n.LinkSpeed)) line1 += $" · 协商 {n.LinkSpeed}";
        if (!string.IsNullOrWhiteSpace(n.Ssid)) line1 += $" · SSID {n.Ssid}";
        if (!string.IsNullOrWhiteSpace(n.Signal)) line1 += $" · 信号 {n.Signal}";
        TxtNetAdapter.Text = string.IsNullOrWhiteSpace(line1) ? "未检测到活动网络适配器" : line1;
        TxtNetAddress.Text = $"IPv4 {n.IPv4} · 网关 {n.Gateway}";
        TxtNetTraffic.Text = $"累计上传 {n.TotalSent} · 累计下载 {n.TotalReceived}";
        TxtNetAdapter.ToolTip = $"{n.AdapterName}\n{n.AdapterDescription}";
    }

    private void UpdateHardwareInfoCard()
    {
        var hw = HardwareDetailService.Get(_svc);
        TxtHwCpu.Text = hw.Cpu;
        TxtHwGpu.Text = hw.Gpu;
        TxtHwBoard.Text = hw.Motherboard;
        TxtHwBios.Text = hw.Bios;
        TxtHwOs.Text = hw.Os;
        TxtHwMem.Text = hw.Memory;
        TxtHwUptime.Text = hw.Uptime;
        TxtHwCpu.ToolTip = hw.Cpu;
        TxtHwGpu.ToolTip = hw.Gpu;
        TxtHwBoard.ToolTip = hw.Motherboard;
        TxtHwBios.ToolTip = hw.Bios;
        TxtHwOs.ToolTip = hw.Os;
        _lastHwClipboardText =
            $"CPU: {hw.Cpu}\n显卡: {hw.Gpu}\n主板: {hw.Motherboard}\nBIOS: {hw.Bios}\n系统: {hw.Os}\n内存: {hw.Memory}\n运行时长: {hw.Uptime}";
    }

    private void BtnCopyHwInfo_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrEmpty(_lastHwClipboardText)) UpdateHardwareInfoCard();
            Clipboard.SetDataObject(_lastHwClipboardText, true);
            BtnCopyHwInfo.Content = "已复制";
            TxtStatus.Text = "硬件信息已复制到剪贴板";
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            timer.Tick += (_, __) =>
            {
                timer.Stop();
                try { BtnCopyHwInfo.Content = "复制"; } catch { }
            };
            timer.Start();
        }
        catch { }
    }

    private void UpdateChartRanking()
    {
        string metric = _chartMode switch
        {
            "temp" => "load",
            "voltage" => "load",
            "power" => "power",
            "disk" => "disk",
            "mem" => "mem",
            "net" => "net",
            _ => null
        };
        if (metric == null)
        {
            ChartRankPanel.Visibility = Visibility.Collapsed;
            return;
        }
        ChartRankPanel.Visibility = Visibility.Visible;
        TxtChartRankTitle.Text = metric switch
        {
            "load" => "CPU / GPU 负载 Top5",
            "power" => "功耗估算 Top5",
            "disk" => "磁盘吞吐 Top5",
            "net" => "TCP 流量 Top5",
            _ => "内存占用 Top5"
        };
        bool pinned = _pinnedRankTimeUtc.HasValue;
        TxtChartRankScope.Text = pinned
            ? $"已选 {_pinnedRankLabel}"
            : _chartMinutes == 60 ? "近 1 小时平均" : $"近 {_chartMinutes} 分钟平均";
        var list = pinned
            ? _svc?.GetProcessRankingAt(metric, _pinnedRankTimeUtc.Value) ?? new List<ProcRankEntry>()
            : _svc?.GetProcessRanking(metric, _chartMinutes) ?? new List<ProcRankEntry>();
        TxtChartRankEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (list.Count == 0)
        {
            if (pinned) TxtChartRankEmpty.Text = "该时间点暂无进程采样";
            else if (metric == "power" && !(_svc?.Latest?.CpuPower.HasValue ?? false) && !(_svc?.Latest?.GpuPower.HasValue ?? false))
                TxtChartRankEmpty.Text = "未读到 CPU / GPU 功耗，暂无估算排行";
            else if (metric == "net") TxtChartRankEmpty.Text = "正在采样 TCP 流量（UDP/QUIC 暂不计入）…";
            else TxtChartRankEmpty.Text = "正在采样进程数据…";
        }
        Brush valueBrush = metric switch
        {
            "power" => UiPalette.Power,
            "disk" => UiPalette.Purple,
            "mem" => UiPalette.Ok,
            "net" => UiPalette.Warn,
            _ => UiPalette.Accent
        };
        for (int i = 0; i < 5; i++)
        {
            var row = _rankRows[i];
            if (i >= list.Count)
            {
                row.Visibility = Visibility.Collapsed;
                row.ToolTip = null;
                continue;
            }
            var e = list[i];
            row.Visibility = Visibility.Visible;
            _rankNumbers[i].Text = (i + 1).ToString();
            if (i == 0)
            {
                _rankBadges[i].Background = UiPalette.Frozen("#3B3016");
                _rankNumbers[i].Foreground = UiPalette.Power;
            }
            else if (i == 1)
            {
                _rankBadges[i].Background = UiPalette.Frozen("#28323F");
                _rankNumbers[i].Foreground = UiPalette.Frozen("#C9D4E3");
            }
            else if (i == 2)
            {
                _rankBadges[i].Background = UiPalette.Frozen("#35271A");
                _rankNumbers[i].Foreground = UiPalette.Frozen("#DDA36A");
            }
            else
            {
                _rankBadges[i].Background = UiPalette.Frozen("#1B2736");
                _rankNumbers[i].Foreground = UiPalette.Dim;
            }
            _rankNames[i].Text = e.Name ?? "";
            _rankValues[i].Text = $"{e.Value:0.0}%";
            _rankValues[i].Foreground = valueBrush;
            string detail;
            switch (metric)
            {
                case "load":
                    detail = $"CPU {e.CpuPct:0.0}% · GPU {e.GpuPct:0.0}%";
                    break;
                case "power":
                    detail = $"估算功耗 {e.Amount:0.0} W，占 CPU+GPU 总功耗 {e.Value:0.0}%";
                    break;
                case "disk":
                    detail = $"平均吞吐 {RateFormat.PerSec(e.Amount)}，占磁盘总吞吐 {e.Value:0.0}%";
                    break;
                case "net":
                    detail = $"平均 {RateFormat.PerSec(e.Amount)}（上下行合计），占已统计 TCP 流量 {e.Value:0.0}%";
                    break;
                default:
                    detail = $"平均占用 {e.Amount:0.0} GB，占物理内存 {e.Value:0.0}%";
                    break;
            }
            row.ToolTip = $"{e.Name}\n{detail}";
        }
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
        if (string.IsNullOrEmpty(id) || id == GlobalFanId) return;
        if (_cfg.GlobalControl)
        {
            _cfg.GlobalControl = false;
            _svc.SetGlobalControl(false);
        }
        _selectedFanId = id;
        _cfg.SelectedFanId = id;
        _save();
        RefreshFromLatest(true);
    }

    private void SelectGlobal()
    {
        _selectedFanId = GlobalFanId;
        _cfg.SelectedFanId = GlobalFanId;
        _cfg.GlobalControl = true;
        _svc.SetGlobalControl(true);
        _save();
        RefreshFromLatest(true);
    }

    private static ChannelView BuildGlobalView(IReadOnlyList<ChannelView> channels)
    {
        var ctrl = channels.Where(c => c.CanControl).ToList();
        if (ctrl.Count == 0) ctrl = channels.ToList();
        var rpms = ctrl.Where(c => c.Rpm.HasValue).Select(c => c.Rpm.Value).ToList();
        var pwms = ctrl.Where(c => c.Pwm.HasValue).Select(c => c.Pwm.Value).ToList();
        return new ChannelView
        {
            Id = GlobalFanId,
            Name = "全局控制",
            Kind = "global",
            CanControl = true,
            HasFan = ctrl.Any(c => c.HasFan),
            Rpm = rpms.Count > 0 ? rpms.Sum() : null,
            Pwm = pwms.Count > 0 ? pwms.Average() : null,
            Mode = FanMode.Curve,
            TempSource = TempSources.GlobalKey,
            RpmHistory = null
        };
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

        // 第一行：左侧全局控制 + 风扇切换按钮，右侧转速/占空比
        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tabWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        ui.BtnGlobal = new Button
        {
            Content = "全局控制",
            Style = (Style)FindResource("ChipBtn"),
            Height = 22,
            FontSize = 9.5,
            Padding = new Thickness(7, 0, 7, 0),
            Margin = new Thickness(0, 0, 4, 3),
            Tag = GlobalFanId,
            Focusable = false,
            ToolTip = "用一套曲线控制全部风扇；按 CPU 封装 / 显卡核心较高温度调节"
        };
        ui.BtnGlobal.Click += (_, __) => SelectGlobal();
        ui.FanTabButtons[GlobalFanId] = ui.BtnGlobal;
        tabWrap.Children.Add(ui.BtnGlobal);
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
            tb.Click += (_, __) => OnFanTabClick(cid);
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
        var srcRow = new DockPanel { Margin = new Thickness(0, 0, 0, 0) };
        ui.BtnFanProtect = new Button
        {
            Content = "防抖 开",
            Style = (Style)FindResource("ChipBtn"),
            Height = 19,
            FontSize = 9.5,
            Padding = new Thickness(8, 0, 8, 0),
            Margin = new Thickness(4, 0, 0, 4),
            Focusable = false,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top
        };
        ui.BtnFanProtect.Click += (_, __) => ToggleFanSmoothProtect(ui);
        ui.BtnFanEdit = new Button
        {
            Content = "编辑",
            Style = (Style)FindResource("ChipBtn"),
            Height = 19,
            FontSize = 9.5,
            Padding = new Thickness(8, 0, 8, 0),
            Margin = new Thickness(4, 0, 0, 4),
            Focusable = false,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            ToolTip = "编辑风扇接口的显示/隐藏"
        };
        ui.BtnFanEdit.Click += (_, __) => ToggleFanEditMode(ui);
        // DockPanel 先放的右停靠控件更靠右：编辑在防抖开关右侧
        DockPanel.SetDock(ui.BtnFanEdit, Dock.Right);
        srcRow.Children.Add(ui.BtnFanEdit);
        DockPanel.SetDock(ui.BtnFanProtect, Dock.Right);
        srcRow.Children.Add(ui.BtnFanProtect);
        srcRow.Children.Add(srcWrap);
        ep.Children.Add(srcRow);

        ui.TxtGlobalTemps = new TextBlock
        {
            Text = "",
            FontSize = 10,
            Foreground = UiPalette.Sub,
            Margin = new Thickness(2, 0, 0, 4),
            Visibility = Visibility.Collapsed
        };
        ep.Children.Add(ui.TxtGlobalTemps);

        ui.Graph = new CurveGraph { Height = 168, Margin = new Thickness(0, 0, 0, 0) };
        ui.Graph.PointsChanged += () => { if (!string.IsNullOrEmpty(_selectedFanId)) OnCurveDragged(_selectedFanId, ui); };
        ui.Graph.SelectionChanged += () => SyncCurveSelection(ui);
        ep.Children.Add(ui.Graph);

        // 选中点精确编辑行 + 保存预设
        var selRow = new DockPanel { Margin = new Thickness(2, 4, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        ui.BtnSavePreset = new Button
        {
            Content = "保存预设",
            Style = (Style)FindResource("ChipBtn"),
            Height = 19,
            FontSize = 9.5,
            Padding = new Thickness(8, 0, 8, 0),
            Background = UiPalette.ChipBg,
            Foreground = UiPalette.Dim,
            Opacity = 0.55,
            IsEnabled = false
        };
        ToolTipService.SetShowOnDisabled(ui.BtnSavePreset, true);
        ui.BtnSavePreset.Click += (_, __) =>
        {
            if (!string.IsNullOrEmpty(_selectedFanId)) SaveCurrentCurveToPreset(_selectedFanId);
        };
        DockPanel.SetDock(ui.BtnSavePreset, Dock.Right);
        selRow.Children.Add(ui.BtnSavePreset);

        var selLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        selLeft.Children.Add(new TextBlock { Text = "选中点", FontSize = 10, Foreground = UiPalette.Sub, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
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
        selLeft.Children.Add(ui.EdT);
        selLeft.Children.Add(new TextBlock { Text = "℃", FontSize = 10, Foreground = UiPalette.Sub, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 6, 0) });
        selLeft.Children.Add(ui.EdP);
        selLeft.Children.Add(new TextBlock { Text = "%", FontSize = 10, Foreground = UiPalette.Sub, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 6, 0) });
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
        selLeft.Children.Add(ui.BtnDel);
        selLeft.Children.Add(new TextBlock { Text = "点空白加点 · 拖动调整", FontSize = 9, Foreground = UiPalette.Dim, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        selRow.Children.Add(selLeft);
        ep.Children.Add(selRow);

        ui.EdT.LostFocus += (_, __) => { if (!string.IsNullOrEmpty(_selectedFanId)) CommitCurveEdit(_selectedFanId, ui, true); };
        ui.EdP.LostFocus += (_, __) => { if (!string.IsNullOrEmpty(_selectedFanId)) CommitCurveEdit(_selectedFanId, ui, false); };
        ui.EdT.KeyDown += (_, e) => { if (e.Key == Key.Enter && !string.IsNullOrEmpty(_selectedFanId)) { CommitCurveEdit(_selectedFanId, ui, true); e.Handled = true; } };
        ui.EdP.KeyDown += (_, e) => { if (e.Key == Key.Enter && !string.IsNullOrEmpty(_selectedFanId)) { CommitCurveEdit(_selectedFanId, ui, false); e.Handled = true; } };

        ui.TxtCurveLive = new TextBlock { Text = "", FontSize = 9.5, Foreground = UiPalette.Sub, Margin = new Thickness(2, 3, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, Visibility = Visibility.Collapsed };
        // 曲线下方实时温升/占空比说明已移除，不再加入布局

        ui.CurvePanel = ep;
        sp.Children.Add(ep);

        ui.Spark = new Sparkline { Height = 14, Margin = new Thickness(0, 3, 0, 0), Stroke = UiPalette.Accent, FixedMin = 0 };
        sp.Children.Add(ui.Spark);

        ui.Card = card;
        return ui;
    }

    private void UpdateFanProtectButton(ChannelUi ui)
    {
        if (ui?.BtnFanProtect == null) return;
        bool on = _cfg.FanSmoothProtect;
        ui.BtnFanProtect.Content = on ? "防抖 开" : "防抖 关";
        SetChipActive(ui.BtnFanProtect, on);
        ui.BtnFanProtect.ToolTip = on
            ? "风扇曲线防抖保护已开启（3℃回差 · 2 秒响应 · 30% 起转）"
            : "风扇曲线防抖保护已关闭";
    }

    private void ToggleFanSmoothProtect(ChannelUi ui)
    {
        _cfg.FanSmoothProtect = !_cfg.FanSmoothProtect;
        _save();
        UpdateFanProtectButton(ui);
        try { _svc.Kick(); } catch { }
    }

    private void UpdateCard(ChannelUi ui, ChannelView v)
    {
        ui.Id = v.Id;
        var cc = _svc.GetConfig(v.Id);
        UpdateFanProtectButton(ui);
        bool noFan = !v.HasFan;
        var mode = cc.Mode == FanMode.Manual ? FanMode.Curve : cc.Mode;

        ui.TxtRpm.Text = v.Rpm.HasValue ? Math.Round(v.Rpm.Value).ToString("0") : "--";
        ui.TxtRpm.Foreground = noFan ? UiPalette.Dim : UiPalette.Text;
        ui.TxtPwm.Text = v.Pwm.HasValue ? $"{v.Pwm.Value:0}%" : "—";

        if (noFan)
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
            if (cc.Points == null || cc.Points.Count < 2) cc.Points = _svc.GetPresetPoints("low", v.Id);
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

    private bool IsChannelHidden(string id)
        => !string.IsNullOrEmpty(id) && _cfg.HiddenChannels != null &&
           _cfg.HiddenChannels.Any(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));

    private void OnFanTabClick(string id)
    {
        if (string.IsNullOrEmpty(id) || id == GlobalFanId) return;
        if (_fanEditing) ToggleHiddenChannel(id);
        else SelectFan(id);
    }

    private void ToggleHiddenChannel(string id)
    {
        if (string.IsNullOrEmpty(id) || id == GlobalFanId) return;
        _cfg.HiddenChannels ??= new List<string>();
        string existing = _cfg.HiddenChannels.FirstOrDefault(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        if (existing != null) _cfg.HiddenChannels.Remove(existing);
        else _cfg.HiddenChannels.Add(id);
        _save();
        RefreshFromLatest(true);
        ScheduleReposition();
    }

    private void ToggleFanEditMode(ChannelUi ui)
    {
        _fanEditing = !_fanEditing;
        if (!_fanEditing)
        {
            // 退出编辑时收起临时展开的全部接口，只保留用户勾选显示的接口
            _cfg.Expanded = false;
            _save();
        }
        UpdateTitleButtons();
        RefreshFromLatest(true);
        ScheduleReposition();
    }

    private static StackPanel BuildFanEditContent(string label, bool hidden)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new TextBlock
        {
            Text = hidden ? "＋" : "✓",
            FontSize = 9,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 3, 0)
        });
        sp.Children.Add(new TextBlock { Text = label, FontSize = 9.5, VerticalAlignment = VerticalAlignment.Center });
        return sp;
    }

    private void UpdateFanTabs(ChannelUi ui, IReadOnlyList<ChannelView> channels, ChannelView activeFan)
    {
        if (ui == null) return;

        // 能识别到在转的风扇排前面；其余保持原顺序（OrderByDescending 是稳定排序）
        var ordered = channels.OrderByDescending(IsFanRunning).ToList();
        string key = string.Join("|", ordered.Select(c => c.Id));
        if (ui.FanTabOrderKey != key)
        {
            ui.FanTabOrderKey = key;
            ui.FanTabs.Children.Clear();
            if (ui.BtnGlobal != null) ui.FanTabs.Children.Add(ui.BtnGlobal);
            foreach (var c in ordered)
                if (ui.FanTabButtons.TryGetValue(c.Id, out var btn))
                    ui.FanTabs.Children.Add(btn);
        }

        string hiddenSig = _cfg.HiddenChannels == null
            ? ""
            : string.Join(",", _cfg.HiddenChannels.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        string runningSig = string.Join(",", ordered.Where(IsFanRunning).Select(c => c.Id));
        string styleKey = $"{(_fanEditing ? 1 : 0)}|{(_cfg.Expanded ? 1 : 0)}|{hiddenSig}|{runningSig}";
        bool restyle = ui.FanTabStyleKey != styleKey;
        if (restyle)
        {
            ui.FanTabStyleKey = styleKey;
            foreach (var c in ordered)
            {
                if (!ui.FanTabButtons.TryGetValue(c.Id, out var btn)) continue;
                bool hidden = IsChannelHidden(c.Id);
                bool visible = _fanEditing || !hidden || _cfg.Expanded;
                btn.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                if (_fanEditing)
                {
                    btn.Content = BuildFanEditContent(FanTabLabel(c), hidden);
                    btn.Opacity = hidden ? 0.45 : 1;
                    btn.ToolTip = hidden ? "已隐藏 · 点击恢复显示" : "显示中 · 点击隐藏";
                }
                else
                {
                    btn.Content = FanTabLabel(c);
                    btn.Opacity = 1;
                    btn.ToolTip = null;
                }
            }
            if (ui.BtnFanEdit != null)
            {
                ui.BtnFanEdit.Content = _fanEditing ? "完成" : "编辑";
                ui.BtnFanEdit.ToolTip = _fanEditing ? "完成编辑并收起已隐藏的风扇接口" : "编辑风扇接口的显示/隐藏";
            }
        }

        if (ui.BtnGlobal != null)
        {
            SetChipActive(ui.BtnGlobal, _cfg.GlobalControl);
            ui.BtnGlobal.Opacity = 1;
        }
        if (ui.BtnFanEdit != null)
        {
            ui.BtnFanEdit.Background = _fanEditing ? UiPalette.AccentDeep : UiPalette.ChipBg;
            ui.BtnFanEdit.Foreground = _fanEditing ? Brushes.White : UiPalette.Sub;
            ui.BtnFanEdit.Opacity = 1;
        }

        foreach (var c in ordered)
        {
            if (!ui.FanTabButtons.TryGetValue(c.Id, out var btn)) continue;
            bool active = !_cfg.GlobalControl && activeFan != null && c.Id == activeFan.Id;
            bool hidden = IsChannelHidden(c.Id);
            SetChipActive(btn, active);
            if (_fanEditing && hidden)
            {
                btn.Background = UiPalette.ChipBg;
                btn.Foreground = UiPalette.Dim;
            }
            else if (!_fanEditing && _cfg.Expanded && IsFanRunning(c) && !active)
            {
                btn.Background = UiPalette.RunningBlueSoft;
                btn.Foreground = UiPalette.RunningBlue;
            }
        }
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
                cc.Points = _svc.GetPresetPoints("low", id);
            _svc.ResetCurveState(id);
        }
        _cfg.ActivePreset = "";
        if (_cfg.ActiveChannelPresets != null) _cfg.ActiveChannelPresets[id] = "";
        _save();
        _svc.Kick();
        RefreshFromLatest(true);
    }

    // ---------- 预设与底栏 ----------

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string key)
        {
            if (_cfg.GlobalControl)
            {
                _svc.ApplyGlobalPreset(key);
            }
            else if (!string.IsNullOrEmpty(_selectedFanId) && _selectedFanId != GlobalFanId)
            {
                _svc.ApplyPresetToChannel(_selectedFanId, key);
            }
            _save();
            RefreshFromLatest(true);
        }
    }

    private void RefreshPowerPlanUi()
    {
        string key = "";
        Guid active = PowerPlanService.GetActiveGuid();
        if (active != Guid.Empty)
        {
            string planName = PowerPlanService.GetFriendlyName(active);
            if (Guid.TryParse(_cfg.LowPowerPlanGuid, out var low) && active == low) key = "low";
            else if (planName.Contains("HubSMX 低功耗")) key = "low";
            else if (active == PowerPlanService.BalancedGuid) key = "restore";
            else if (Guid.TryParse(_cfg.UltimatePowerPlanGuid, out var ult) && active == ult) key = "ultimate";
            else if (planName.Contains("卓越性能") || planName.Equals("Ultimate Performance", StringComparison.OrdinalIgnoreCase)) key = "ultimate";
        }
        _activePowerKey = key;
        foreach (var kv in _powerButtons) SetChipActive(kv.Value, kv.Key == key);
    }

    // ---------- 显卡功耗上限 ----------

    private void InitGpuPowerUi()
    {
        GpuPowerCard.Visibility = Visibility.Collapsed;
        _gpuPowerApplyTimer.Tick += (_, __) =>
        {
            _gpuPowerApplyTimer.Stop();
            ApplyGpuPowerFromSlider();
        };
        SlGpuPower.ValueChanged += v =>
        {
            if (!_gpuPowerReady) return;
            UpdateGpuPowerTexts((int)Math.Round(v));
            _gpuPowerApplyTimer.Stop();
            _gpuPowerApplyTimer.Start();
        };
        _ = LoadGpuPowerInfoAsync();
    }

    private Task LoadGpuPowerInfoAsync()
    {
        return Task.Run(() =>
        {
            GpuPowerInfo info = null;
            try { info = GpuPowerService.Query(); } catch { }
            try
            {
                Dispatcher.BeginInvoke(new Action(() => ApplyGpuPowerInfo(info)));
            }
            catch { }
        });
    }

    private static int GpuPowerToDisplayPercent(GpuPowerInfo info, double raw)
    {
        if (info.IsPercent) return (int)Math.Round(raw);
        if (info.Default <= 0) return 0;
        return (int)Math.Round((raw - info.Default) / info.Default * 100.0);
    }

    private string FormatGpuPowerValue(int v)
    {
        return v > 0 ? $"+{v}%" : $"{v}%";
    }

    private string FormatGpuPowerWatts(int v)
    {
        if (_gpuPowerRawIsPercent) return "";
        double watts = _gpuPowerRawDefault * (1.0 + v / 100.0);
        int rawMin = (int)Math.Ceiling(_gpuPowerRawMin);
        int rawMax = (int)Math.Floor(_gpuPowerRawMax);
        int w = Math.Clamp((int)Math.Round(watts), rawMin, rawMax);
        return $"{w} W";
    }

    private void UpdateGpuPowerTexts(int v)
    {
        TxtGpuPowerVal.Text = FormatGpuPowerValue(v);
        string watts = FormatGpuPowerWatts(v);
        TxtGpuPowerWatts.Text = watts;
        TxtGpuPowerWatts.Visibility = string.IsNullOrEmpty(watts) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyGpuPowerInfo(GpuPowerInfo info)
    {
        if (info == null || !info.Ok)
        {
            GpuPowerCard.Visibility = Visibility.Collapsed;
            return;
        }
        if (!info.IsPercent && info.Default <= 0)
        {
            GpuPowerCard.Visibility = Visibility.Collapsed;
            return;
        }
        int min = info.IsPercent ? (int)Math.Ceiling(info.Min) : GpuPowerToDisplayPercent(info, info.Min);
        int max = info.IsPercent ? (int)Math.Floor(info.Max) : GpuPowerToDisplayPercent(info, info.Max);
        if (max <= min)
        {
            GpuPowerCard.Visibility = Visibility.Collapsed;
            return;
        }
        int cur = Math.Clamp(GpuPowerToDisplayPercent(info, info.Current), min, max);
        _gpuPowerRawIsPercent = info.IsPercent;
        _gpuPowerRawMin = info.Min;
        _gpuPowerRawMax = info.Max;
        _gpuPowerRawDefault = info.Default;
        _gpuPowerMin = min;
        _gpuPowerMax = max;
        _gpuPowerCur = cur;
        SlGpuPower.Min = min;
        SlGpuPower.Max = max;
        SlGpuPower.Value = cur;
        TxtGpuPowerMin.Text = FormatGpuPowerValue(min);
        TxtGpuPowerMax.Text = FormatGpuPowerValue(max);
        UpdateGpuPowerTexts(cur);
        TxtGpuPowerRange.Text = "默认 0%";
        TxtGpuPowerTip.Text = info.IsPercent
            ? $"说明：百分比为相对默认功耗的偏移；AMD 驱动原生范围 {FormatGpuPowerValue(min)} ~ {FormatGpuPowerValue(max)}"
            : $"说明：百分比为相对默认功耗（{info.Default:0} W）的偏移；NVIDIA 原生范围 {info.Min:0} W ~ {info.Max:0} W";
        SlGpuPower.Interactive = true;
        SlGpuPower.InvalidateVisual();
        _gpuPowerReady = true;
        GpuPowerCard.Visibility = Visibility.Visible;
    }

    private void ApplyGpuPowerFromSlider()
    {
        if (!_gpuPowerReady || _gpuPowerApplying) return;
        if (SlGpuPower.Dragging)
        {
            _gpuPowerApplyTimer.Stop();
            _gpuPowerApplyTimer.Start();
            return;
        }
        int target = Math.Clamp((int)Math.Round(SlGpuPower.Value), _gpuPowerMin, _gpuPowerMax);
        if (target == _gpuPowerCur) return;
        int rawTarget;
        if (_gpuPowerRawIsPercent)
        {
            rawTarget = target;
        }
        else
        {
            double watts = _gpuPowerRawDefault * (1.0 + target / 100.0);
            rawTarget = (int)Math.Round(watts);
            int rawMin = (int)Math.Ceiling(_gpuPowerRawMin);
            int rawMax = (int)Math.Floor(_gpuPowerRawMax);
            rawTarget = Math.Clamp(rawTarget, rawMin, rawMax);
        }
        _gpuPowerApplying = true;
        _ = Task.Run(() =>
        {
            GpuPowerSetResult res;
            try { res = GpuPowerService.SetLimit(rawTarget); }
            catch (Exception ex) { res = new GpuPowerSetResult { Ok = false, Error = ex.Message }; }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _gpuPowerApplying = false;
                if (res.Ok)
                {
                    _gpuPowerCur = target;
                    UpdateGpuPowerTexts(target);
                    int want = Math.Clamp((int)Math.Round(SlGpuPower.Value), _gpuPowerMin, _gpuPowerMax);
                    if (want != _gpuPowerCur)
                    {
                        _gpuPowerApplyTimer.Stop();
                        _gpuPowerApplyTimer.Start();
                    }
                }
                else
                {
                    TxtStatus.Text = "设置显卡功耗失败：" + (string.IsNullOrEmpty(res.Error) ? "未知错误" : res.Error);
                    SlGpuPower.Value = _gpuPowerCur;
                    UpdateGpuPowerTexts(_gpuPowerCur);
                    SlGpuPower.InvalidateVisual();
                }
            }));
        });
    }

    private void PowerMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string mode) return;
        try
        {
            Guid target = Guid.Empty;
            if (mode == "low")
            {
                target = PowerPlanService.EnsureLowPowerPlan(_cfg.LowPowerPlanGuid, out bool created);
                if (created)
                {
                    _cfg.LowPowerPlanGuid = target.ToString("D");
                    _save();
                }
            }
            else if (mode == "restore")
            {
                target = PowerPlanService.BalancedGuid;
            }
            else if (mode == "ultimate")
            {
                target = PowerPlanService.EnsureUltimatePlan(_cfg.UltimatePowerPlanGuid, out bool created);
                if (created)
                {
                    _cfg.UltimatePowerPlanGuid = target.ToString("D");
                    _save();
                }
            }

            if (!PowerPlanService.SetActive(target, out string err))
            {
                TxtStatus.Text = "切换电源模式失败：" + (string.IsNullOrEmpty(err) ? "未知错误" : err);
                return;
            }
            if (mode == "ultimate" && target != Guid.Empty && _cfg.UltimatePowerPlanGuid != target.ToString("D"))
            {
                _cfg.UltimatePowerPlanGuid = target.ToString("D");
                _save();
            }
            RefreshPowerPlanUi();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "切换电源模式失败：" + ex.Message;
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

    private async void BtnUpdateAction_Click(object sender, RoutedEventArgs e)
    {
        if (_checkingUpdate || UpdateService.IsDownloading || UpdateService.IsInstalling) return;
        var r = UpdateService.LastResult;
        if (r != null && r.UpdateAvailable)
        {
            if (UpdateService.IsDownloaded(r))
            {
                await InstallDownloadedUpdateAsync(r);
                return;
            }
            await DownloadUpdateAsync(r);
            return;
        }
        await CheckUpdateAsync();
    }

    private void BtnUpdateNotes_Click(object sender, RoutedEventArgs e)
    {
        UpdateDialog.Open(UpdateService.LastResult);
    }

    private async Task CheckUpdateAsync()
    {
        _checkingUpdate = true;
        try
        {
            RefreshUpdateCard();
            await UpdateService.CheckAsync();
            var r = UpdateService.LastResult;
            if (r != null && r.UpdateAvailable)
                await DownloadUpdateAsync(r);
        }
        catch { }
        finally
        {
            _checkingUpdate = false;
            RefreshUpdateCard();
        }
    }

    private async Task DownloadUpdateAsync(UpdateCheckResult r)
    {
        if (r == null || !r.UpdateAvailable) return;
        RefreshUpdateCard();
        await UpdateService.DownloadAsync(r);
        RefreshUpdateCard();
    }

    private async Task InstallDownloadedUpdateAsync(UpdateCheckResult r)
    {
        if (r == null || !r.UpdateAvailable) return;
        try
        {
            BtnUpdateAction.IsEnabled = false;
            BtnUpdateAction.Content = "正在准备…";
            TxtUpdateStatus.Text = $"正在准备安装 v{r.LatestVersion}";
            TxtUpdateDetail.Text = "正在解压更新包，请稍候…";
            string source = await UpdateService.ExtractDownloadedAsync(r);
            if (!UpdateService.LaunchInstaller(source, out string err))
            {
                UpdateService.SetDownloadError("启动安装失败：" + err);
                RefreshUpdateCard();
                Notify?.Invoke("HubSMX 更新失败", err);
                return;
            }
            await Task.Delay(180);
            _exit();
        }
        catch (Exception ex)
        {
            UpdateService.SetDownloadError("准备安装失败：" + ex.Message);
            RefreshUpdateCard();
            Notify?.Invoke("HubSMX 更新失败", ex.Message);
        }
    }

    private void OnUpdateChecked(UpdateCheckResult r)
    {
        try
        {
            if (Dispatcher.CheckAccess()) { ApplyDownloadCount(r); RefreshUpdateCard(); }
            else Dispatcher.BeginInvoke(new Action(() => { ApplyDownloadCount(r); RefreshUpdateCard(); }));
        }
        catch { }
    }

    private void OnUpdateStateChanged()
    {
        try
        {
            if (Dispatcher.CheckAccess()) RefreshUpdateCard();
            else Dispatcher.BeginInvoke(new Action(RefreshUpdateCard));
        }
        catch { }
    }

    private void RefreshUpdateCard()
    {
        try
        {
            if (TxtUpdateStatus == null || BtnUpdateAction == null) return;
            var r = UpdateService.LastResult;
            ApplyDownloadCount(r);

            bool downloading = UpdateService.IsDownloading;
            bool installing = UpdateService.IsInstalling;
            bool updateAvail = r != null && r.UpdateAvailable;
            bool downloaded = updateAvail && UpdateService.IsDownloaded(r);

            if (UpdateProgressTrack != null)
                UpdateProgressTrack.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
            if (UpdateProgressFill != null)
                UpdateProgressFill.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
            UpdateUpdateProgressWidth();

            string status, detail, action;
            bool enabled = true;
            if (installing)
            {
                status = r != null && r.UseDelta ? "正在安装增量更新…" : "正在安装更新…";
                detail = "HubSMX 将自动重启，请稍候";
                action = "正在安装…";
                enabled = false;
            }
            else if (downloading)
            {
                int pct = (int)Math.Round(Math.Clamp(UpdateService.DownloadProgress, 0, 1) * 100);
                bool delta = r != null && r.UseDelta;
                status = delta ? $"正在下载增量包 v{r?.LatestVersion} · {pct}%" : $"正在下载 v{r?.LatestVersion} · {pct}%";
                detail = delta ? "仅下载本版改动文件，完成后可直接安装" : "请稍候，下载完成后可直接安装";
                action = "下载中…";
                enabled = false;
            }
            else if (updateAvail)
            {
                if (downloaded)
                {
                    status = r.UseDelta ? $"v{r.LatestVersion} 增量包已下载完成" : $"v{r.LatestVersion} 已下载完成";
                    detail = r.UseDelta
                        ? (string.IsNullOrEmpty(r.DownloadDigest)
                            ? "增量更新包已下载完成，可以开始安装。"
                            : "增量包已通过 SHA256 校验，可以开始安装。")
                        : (string.IsNullOrEmpty(r.DownloadDigest)
                            ? "安装包已下载完成，可以开始安装。"
                            : "安装包已通过 SHA256 校验，可以开始安装。");
                    action = "立即安装";
                }
                else if (!string.IsNullOrEmpty(UpdateService.DownloadError))
                {
                    status = $"v{r.LatestVersion} 下载失败";
                    detail = UpdateService.DownloadError;
                    action = "重新下载";
                }
                else
                {
                    status = $"发现新版本 v{r.LatestVersion}";
                    detail = r.UseDelta
                        ? $"增量包 v{r.CurrentVersion} → v{r.LatestVersion} · 点击立即下载"
                        : $"当前 v{r.CurrentVersion} · 点击立即下载";
                    action = "立即下载";
                }
            }
            else if (_checkingUpdate)
            {
                status = "正在检查更新…";
                detail = $"当前 v{UpdateService.CurrentVersion}";
                action = "检查中…";
                enabled = false;
            }
            else if (r != null && r.Success)
            {
                status = $"已是最新版本 v{r.CurrentVersion}";
                int count = r.Releases != null ? r.Releases.Count : 0;
                detail = count > 0 ? $"共 {count} 个历史版本可查看" : "启动时自动检查更新";
                action = "检查更新";
            }
            else if (r != null && !r.Success)
            {
                status = "检查更新失败";
                detail = string.IsNullOrEmpty(r.Error) ? "请检查网络连接" : r.Error;
                action = "重试";
            }
            else
            {
                status = $"当前 v{UpdateService.CurrentVersion} · 启动时自动检查更新";
                detail = "点击右侧按钮检查更新";
                action = "检查更新";
            }

            TxtUpdateStatus.Text = status;
            TxtUpdateDetail.Text = detail;
            BtnUpdateAction.Content = action;
            BtnUpdateAction.IsEnabled = enabled && !_checkingUpdate;

            if (downloaded && !IsVisible && r != null && _lastNotifiedUpdateVersion != r.LatestVersion)
            {
                _lastNotifiedUpdateVersion = r.LatestVersion;
                try { Notify?.Invoke("HubSMX 更新", $"v{r.LatestVersion} 已下载完成，可在设置中立即安装。"); } catch { }
            }
        }
        catch { }
    }

    private void UpdateUpdateProgressWidth()
    {
        try
        {
            if (UpdateProgressTrack == null || UpdateProgressFill == null) return;
            double w = UpdateProgressTrack.ActualWidth;
            if (w <= 0) return;
            UpdateProgressFill.Width = Math.Max(0, w * Math.Clamp(UpdateService.DownloadProgress, 0, 1));
        }
        catch { }
    }

    private void ApplyDownloadCount(UpdateCheckResult r)
    {
        try
        {
            if (TxtDownloadCount == null) return;
            if (r != null && r.DownloadCount >= 0)
            {
                TxtDownloadCount.Text = $"下载 {r.DownloadCount:N0} 次";
                TxtDownloadCount.Visibility = Visibility.Visible;
            }
            else
            {
                TxtDownloadCount.Text = "";
                TxtDownloadCount.Visibility = Visibility.Collapsed;
            }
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
        MainScroll.Visibility = page == null ? Visibility.Visible : Visibility.Collapsed;
        MainPanel.Visibility = page == null ? Visibility.Visible : Visibility.Collapsed;
        if (page == PageSettings)
        {
            // 两个看板内容列表每次进入设置页都默认收起，点击标题展开二级选项
            _taskbarItemsExpanded = false;
            _dashboardItemsExpanded = false;
            ApplyBoardItemsExpanded();
            UpdateTaskbarItemValues();
        }
        if (IsVisible) ScheduleReposition();
    }

    // ---------- 设置页 ----------

    private void InitSettingsUi()
    {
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

        void AddBoardItemRow(StackPanel parent, TaskbarItemDef def, RoutedEventHandler click,
            Dictionary<string, Button> buttons, Dictionary<string, TextBlock> texts)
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
            b.Click += click;
            Grid.SetColumn(b, 0);
            row.Children.Add(b);
            buttons[def.Key] = b;

            var val = new TextBlock
            {
                Text = "—",
                FontSize = 11.5,
                Foreground = (Brush)FindResource("SubB"),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(6, 0, 2, 0)
            };
            Grid.SetColumn(val, 1);
            row.Children.Add(val);
            texts[def.Key] = val;

            parent.Children.Add(row);
        }

        TaskbarItemPanel.Children.Clear();
        _taskbarItemButtons.Clear();
        _taskbarItemValueTexts.Clear();
        foreach (var def in TaskbarItems.All)
            AddBoardItemRow(TaskbarItemPanel, def, TaskbarItem_Click, _taskbarItemButtons, _taskbarItemValueTexts);
        DashboardItemPanel.Children.Clear();
        _dashboardItemButtons.Clear();
        _dashboardItemValueTexts.Clear();
        foreach (var def in DashboardItems.All)
            AddBoardItemRow(DashboardItemPanel, def, DashboardItem_Click, _dashboardItemButtons, _dashboardItemValueTexts);
        _taskbarItemsExpanded = false;
        _dashboardItemsExpanded = false;
        ApplyBoardItemsExpanded();
        if (TxtBandFilter != null) TxtBandFilter.Text = _cfg.BandDeviceFilter ?? "";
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
        if (cur == null)
        {
            if (_brightness == null) return;
            if ((DateTime.UtcNow - _lastBrightRecoveryUtc).TotalSeconds < 3) return;
            _lastBrightRecoveryUtc = DateTime.UtcNow;
            try { _brightness.Refresh(); } catch { return; }
            RefreshBrightnessUi(true);
            return;
        }
        if (!cur.CanSet)
        {
            // 初始枚举失败（显示器休眠/DDC 占用）后不能永久卡在「不支持」：打开面板期间周期性重试恢复
            if (_brightness == null) return;
            if ((DateTime.UtcNow - _lastBrightRecoveryUtc).TotalSeconds < 3) return;
            _lastBrightRecoveryUtc = DateTime.UtcNow;
            try { if (!_brightness.ReadCurrent(cur)) return; } catch { return; }
            if (!cur.CanSet) return;
            RefreshBrightnessUi(false);
            return;
        }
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

    private bool CardShown(string key, bool enabled)
    {
        if (!enabled) return false;
        return !_hiddenCards.Contains(key) || _revealHidden;
    }

    private void ApplyCardVisibilityUi()
    {
        void Set(FrameworkElement el, string key, bool enabled)
        {
            bool vis = CardShown(key, enabled);
            el.Visibility = vis ? Visibility.Visible : Visibility.Collapsed;
            el.Opacity = _hiddenCards.Contains(key) && _revealHidden ? 0.55 : 1.0;
        }
        Set(TempCard, "temp", _cfg.ShowTempCard);
        Set(ChartCard, "chart", _cfg.ShowChartCard);
        Set(FanHeader, "fan", _cfg.ShowFanCard);
        Set(ScrollFans, "fan", _cfg.ShowFanCard);
        if (!CardShown("fan", _cfg.ShowFanCard)) TxtNoFan.Visibility = Visibility.Collapsed;
        TxtNoFan.Opacity = _hiddenCards.Contains("fan") && _revealHidden ? 0.55 : 1.0;
        Set(PeriphCard, "periph", _cfg.ShowPeripheralCard);
        Set(PowerCard, "power", _cfg.ShowPowerCard);
        Set(GpuPowerCard, "gpu_power", _cfg.ShowGpuPowerCard);
        Set(BrightnessCard, "brightness", _cfg.ShowBrightnessCard);
        Set(HealthCard, "health", _cfg.ShowHealthCard);
        Set(PerfRankCard, "perf_rank", _cfg.ShowPerfRankCard);
        Set(DiskHealthCard, "disk_health", _cfg.ShowDiskHealthCard);
        Set(NetDetailCard, "net_detail", _cfg.ShowNetDetailCard);
        Set(HwInfoCard, "hw_info", _cfg.ShowHwInfoCard);
    }

    private static void StyleCardToggle(Button b, string label, bool on)
    {
        if (b == null) return;
        b.Content = $"{label} {(on ? "开" : "关")}";
        SetChipActive(b, on);
    }

    private void SyncSettingsUi()
    {
        StyleToggle(SetHover, _cfg.HoverOpen);
        StyleCardToggle(CardTemp, "温度", _cfg.ShowTempCard);
        StyleCardToggle(CardChart, "走势", _cfg.ShowChartCard);
        StyleCardToggle(CardFan, "风扇曲线", _cfg.ShowFanCard);
        StyleCardToggle(CardPeriph, "外设", _cfg.ShowPeripheralCard);
        StyleCardToggle(CardPower, "电源模式", _cfg.ShowPowerCard);
        StyleCardToggle(CardGpuPower, "显卡功耗", _cfg.ShowGpuPowerCard);
        StyleCardToggle(CardBrightness, "屏幕亮度", _cfg.ShowBrightnessCard);
        StyleCardToggle(CardHealth, "系统健康", _cfg.ShowHealthCard);
        StyleCardToggle(CardPerfRank, "性能排行", _cfg.ShowPerfRankCard);
        StyleCardToggle(CardDiskHealth, "磁盘健康", _cfg.ShowDiskHealthCard);
        StyleCardToggle(CardNetDetail, "网络详情", _cfg.ShowNetDetailCard);
        StyleCardToggle(CardHwInfo, "硬件信息", _cfg.ShowHwInfoCard);
        StyleCardToggle(BtnLowBattery, "低电量提醒", _cfg.LowBatteryAlarm);
        ApplyCardVisibilityUi();
        StyleToggle(SetFullDash, _cfg.FullscreenDashboard);
        StyleToggle(SetDashClickThrough, _cfg.DashboardClickThrough);
        TxtDashOpacity.Text = $"{Math.Clamp(_cfg.DashboardOpacity, 0.2, 1.0) * 100:0}%";
        var dashVis = _cfg.FullscreenDashboard ? Visibility.Visible : Visibility.Collapsed;
        DashOpacityPanel.Visibility = dashVis;
        DashOpacitySep.Visibility = dashVis;
        SlDashOpacity.Interactive = _cfg.FullscreenDashboard;
        StyleToggle(SetStrip, _cfg.ShowTaskbarStrip);
        UpdateAutoStartButton();
        StyleToggle(SetTrayPromote, _cfg.TrayPromoted);
        foreach (var kv in _pollButtons) SetChipActive(kv.Value, kv.Key == _cfg.PollMs);
        TxtHwInfo.Text = "硬件：" + _svc.HwSummary;
        SyncDiagnosticsUi();
        foreach (var kv in _taskbarItemButtons)
        {
            bool on = TaskbarItems.IsOn(_cfg, kv.Key);
            SetChipActive(kv.Value, on);
            if (_taskbarItemValueTexts.TryGetValue(kv.Key, out var vt)) vt.Opacity = on ? 1 : 0.55;
        }
        foreach (var kv in _dashboardItemButtons)
        {
            bool on = DashboardItems.IsOn(_cfg, kv.Key);
            SetChipActive(kv.Value, on);
            if (_dashboardItemValueTexts.TryGetValue(kv.Key, out var vt)) vt.Opacity = on ? 1 : 0.55;
        }
        if (TaskbarItemPanel != null) TaskbarItemPanel.Opacity = _cfg.ShowTaskbarStrip ? 1 : 0.55;
        if (DashboardItemPanel != null) DashboardItemPanel.Opacity = _cfg.FullscreenDashboard ? 1 : 0.55;
        ApplyBoardItemsExpanded();
    }

    private void ApplyBoardItemsExpanded()
    {
        try
        {
            if (TaskbarItemPanel != null)
                TaskbarItemPanel.Visibility = _taskbarItemsExpanded ? Visibility.Visible : Visibility.Collapsed;
            if (DashboardItemPanel != null)
                DashboardItemPanel.Visibility = _dashboardItemsExpanded ? Visibility.Visible : Visibility.Collapsed;
            if (TxtTaskbarItemsSummary != null)
                TxtTaskbarItemsSummary.Text = BuildBoardSummary(TaskbarItems.All, k => TaskbarItems.IsOn(_cfg, k), _taskbarItemsExpanded);
            if (TxtDashboardItemsSummary != null)
                TxtDashboardItemsSummary.Text = BuildBoardSummary(DashboardItems.All, k => DashboardItems.IsOn(_cfg, k), _dashboardItemsExpanded);
        }
        catch { }
    }

    private static string BuildBoardSummary(TaskbarItemDef[] defs, Func<string, bool> isOn, bool expanded)
    {
        int on = 0;
        foreach (var d in defs) if (isOn(d.Key)) on++;
        return $"已开 {on}/{defs.Length} · 点击{(expanded ? "收起" : "展开")} {(expanded ? "▴" : "▾")}";
    }

    private void TaskbarItemsHeader_Click(object sender, MouseButtonEventArgs e)
    {
        _taskbarItemsExpanded = !_taskbarItemsExpanded;
        ApplyBoardItemsExpanded();
        UpdateTaskbarItemValues();
    }

    private void DashboardItemsHeader_Click(object sender, MouseButtonEventArgs e)
    {
        _dashboardItemsExpanded = !_dashboardItemsExpanded;
        ApplyBoardItemsExpanded();
        UpdateTaskbarItemValues();
    }

    private void SyncDiagnosticsUi()
    {
        string cpu = string.IsNullOrWhiteSpace(_cfg.CpuTempSource) ? "auto" : _cfg.CpuTempSource.Trim().ToLowerInvariant();
        string gpu = string.IsNullOrWhiteSpace(_cfg.GpuTempSource) ? "auto" : _cfg.GpuTempSource.Trim().ToLowerInvariant();
        SetChipActive(SetCpuTempAuto, cpu == "auto");
        SetChipActive(SetCpuTempHw, cpu == "lhm");
        SetChipActive(SetCpuTempAcpi, cpu == "acpi");
        SetChipActive(SetGpuTempAuto, gpu == "auto");
        SetChipActive(SetGpuTempDgpu, gpu == "dgpu");
        SetChipActive(SetGpuTempIgpu, gpu == "igpu");
        UpdateDiagSourceInfo(_svc?.Latest);
        UpdateBandStatusUi(_svc?.Latest);
    }

    private void UpdateBandStatusUi(SensorSnapshot s)
    {
        if (TxtBandStatus == null) return;
        if (s != null && s.HeartRate.HasValue)
        {
            TxtBandStatus.Text = $"已连接：{s.HeartRateDevice} · {s.HeartRate.Value} BPM";
        }
        else if (!string.IsNullOrEmpty(s?.HeartRateStatus))
        {
            TxtBandStatus.Text = s.HeartRateStatus;
        }
        else
        {
            TxtBandStatus.Text = "正在扫描手环心率广播…";
        }
    }

    private void BtnBandSave_Click(object sender, RoutedEventArgs e)
    {
        string filter = (TxtBandFilter?.Text ?? "").Trim();
        _cfg.BandDeviceFilter = filter;
        _save();
        try { _svc.SetBandFilter(filter); } catch { }
        if (TxtDiagStatus != null) TxtDiagStatus.Text = "已保存手环设置，正在重新扫描…";
        if (TxtBandStatus != null) TxtBandStatus.Text = string.IsNullOrEmpty(filter)
            ? "已保存，正在扫描小米手环心率广播…"
            : $"已保存，正在扫描手环：{filter}";
    }

    private void TxtBandFilter_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            BtnBandSave_Click(sender, e);
            e.Handled = true;
        }
    }

    private void UpdateDiagSourceInfo(SensorSnapshot s)
    {
        if (TxtDiagSourceInfo == null) return;
        if (s == null || !s.Ready)
        {
            TxtDiagSourceInfo.Text = "当前：等待传感器首次采样…";
            return;
        }
        string cpu = s.CpuTemp.HasValue
            ? $"{s.CpuTemp.Value:0.0}℃（{s.CpuTempSource ?? "未知来源"}）"
            : $"读不到（{s.CpuTempReason ?? "无有效读数"}）";
        string gpu = s.GpuTemp.HasValue
            ? $"{s.GpuTemp.Value:0.0}℃（{s.GpuTempSource ?? "未知来源"}）"
            : $"读不到（{s.GpuTempReason ?? "无有效读数"}）";
        TxtDiagSourceInfo.Text = $"当前 CPU：{cpu}；GPU：{gpu}";
    }

    private static void UpdateTempDiagButton(Button btn, TextBlock value, bool ok, string source, string reason)
    {
        if (btn != null) btn.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
        if (value != null)
        {
            if (ok) value.ToolTip = string.IsNullOrEmpty(source) ? null : "温度来源：" + source;
            else value.ToolTip = "读不到温度" + (string.IsNullOrEmpty(reason) ? "" : "：" + reason);
        }
    }

    private void CpuTempSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tag) return;
        _cfg.CpuTempSource = tag;
        _save();
        SyncDiagnosticsUi();
        try { _svc.Kick(); } catch { }
        if (TxtDiagStatus != null) TxtDiagStatus.Text = "已切换 CPU 温度来源，正在重新读取…";
    }

    private void GpuTempSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tag) return;
        _cfg.GpuTempSource = tag;
        _save();
        SyncDiagnosticsUi();
        try { _svc.Kick(); } catch { }
        if (TxtDiagStatus != null) TxtDiagStatus.Text = "已切换显卡温度来源，正在重新读取…";
    }

    private void BtnDiagReport_Click(object sender, RoutedEventArgs e)
    {
        if (BtnDiagReport == null) return;
        BtnDiagReport.IsEnabled = false;
        BtnDiagReport.Content = "正在生成…";
        try
        {
            string path = SensorDiagnostics.Generate(_svc, _cfg, out string err);
            if (string.IsNullOrEmpty(path))
            {
                if (TxtDiagStatus != null) TxtDiagStatus.Text = "生成失败：" + err;
                TxtStatus.Text = "诊断报告生成失败：" + ErrorText.Friendly(err);
                TxtStatus.ToolTip = err;
                return;
            }
            _lastDiagReportPath = path;
            bool copied = false;
            for (int i = 0; i < 3 && !copied; i++)
            {
                try
                {
                    Clipboard.SetDataObject(path, true);
                    copied = true;
                }
                catch
                {
                    try { System.Threading.Thread.Sleep(45); } catch { }
                }
            }
            if (BtnDiagFolder != null) BtnDiagFolder.Visibility = Visibility.Visible;
            string file = Path.GetFileName(path);
            if (TxtDiagStatus != null)
                TxtDiagStatus.Text = $"已生成：{file}" + (copied ? "（路径已复制）" : "（在桌面）");
            TxtStatus.Text = $"诊断报告已生成到桌面：{file}" + (copied ? "，路径已复制" : "");
            TxtStatus.ToolTip = path;
        }
        catch (Exception ex)
        {
            if (TxtDiagStatus != null) TxtDiagStatus.Text = "生成失败：" + ex.Message;
            TxtStatus.Text = "诊断报告生成失败：" + ErrorText.Friendly(ex.Message);
            TxtStatus.ToolTip = ex.ToString();
        }
        finally
        {
            BtnDiagReport.Content = "生成诊断报告";
            BtnDiagReport.IsEnabled = true;
        }
    }

    private void BtnDiagFolder_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_lastDiagReportPath) || !File.Exists(_lastDiagReportPath)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastDiagReportPath}\"")
            {
                UseShellExecute = true
            });
        }
        catch { }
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

    private void DashboardItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string key) return;
        bool on = !DashboardItems.IsOn(_cfg, key);
        DashboardItems.Set(_cfg, key, on);
        _save();
        SyncSettingsUi();
        UpdateTaskbarItemValues();
        try { _dashboard?.RefreshContentLayout(); } catch { }
    }

    /// <summary>仅在设置页可见时刷新两个看板内容列表中各开关右侧的实时数值，不打开设置不计算。</summary>
    private void UpdateTaskbarItemValues(SensorSnapshot s = null)
    {
        if (PageSettings.Visibility != Visibility.Visible) return;
        s ??= _svc.Latest;
        foreach (var kv in _taskbarItemValueTexts)
        {
            if (s == null || !s.Ready) { kv.Value.Text = "—"; continue; }
            kv.Value.Text = BuildTaskbarItemPreview(kv.Key, s);
        }
        foreach (var kv in _dashboardItemValueTexts)
            kv.Value.Text = BuildDashboardItemPreview(kv.Key, s);
    }

    private string BuildDashboardItemPreview(string key, SensorSnapshot s)
    {
        switch (key)
        {
            case "fps":
                {
                    var f = _fps?.Current;
                    if (f == null || !f.Fps.HasValue) return "—";
                    return f.Low1.HasValue ? $"{f.Fps.Value:0} FPS / 1%L {f.Low1.Value:0}" : $"{f.Fps.Value:0} FPS";
                }
            case "time":
                return DateTime.Now.ToString("HH:mm:ss");
            case "cpu_gpu":
            case "memory":
            case "vram":
            case "disk":
            case "net":
            case "band_hr":
                if (s == null || !s.Ready) return key == "band_hr" ? "-- BPM" : "—";
                return BuildTaskbarItemPreview(key, s);
            default:
                return "—";
        }
    }

    private static string BuildTaskbarItemPreview(string key, SensorSnapshot s)
    {
        string T(double? v) => v.HasValue ? $"{v.Value:0}℃" : "--℃";
        string W(double? v) => v.HasValue ? $"{v.Value:0}W" : "--W";
        string L(double? v) => v.HasValue ? $"{Math.Clamp(v.Value, 0, 100):0}%" : "--%";
        string V(double? v) => v.HasValue ? $"{v.Value:0.00}V" : "--V";
        string Daily(ulong? b) => b.HasValue ? RateFormat.CompactBytes(b.Value) : "--";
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
            case "net_today":
                return $"日↑ {Daily(s.TodayNetUpBytes)} / 日↓ {Daily(s.TodayNetDownBytes)}";
            case "power_chart":
                int cpuW = s.CpuPower.HasValue ? (int)Math.Round(s.CpuPower.Value, MidpointRounding.AwayFromZero) : 0;
                int gpuW = s.GpuPower.HasValue ? (int)Math.Round(s.GpuPower.Value, MidpointRounding.AwayFromZero) : 0;
                return (s.CpuPower.HasValue || s.GpuPower.HasValue) ? $"C+G {cpuW + gpuW}W" : "C+G --W";
            case "band_hr":
                return s.HeartRate.HasValue ? $"{s.HeartRate.Value} BPM" : "-- BPM";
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

    private void CardToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tag) return;
        switch (tag)
        {
            case "temp": _cfg.ShowTempCard = !_cfg.ShowTempCard; break;
            case "chart": _cfg.ShowChartCard = !_cfg.ShowChartCard; break;
            case "fan": _cfg.ShowFanCard = !_cfg.ShowFanCard; break;
            case "periph": _cfg.ShowPeripheralCard = !_cfg.ShowPeripheralCard; break;
            case "power": _cfg.ShowPowerCard = !_cfg.ShowPowerCard; break;
            case "gpu_power": _cfg.ShowGpuPowerCard = !_cfg.ShowGpuPowerCard; break;
            case "brightness": _cfg.ShowBrightnessCard = !_cfg.ShowBrightnessCard; break;
            case "health": _cfg.ShowHealthCard = !_cfg.ShowHealthCard; break;
            case "perf_rank": _cfg.ShowPerfRankCard = !_cfg.ShowPerfRankCard; break;
            case "disk_health": _cfg.ShowDiskHealthCard = !_cfg.ShowDiskHealthCard; break;
            case "net_detail": _cfg.ShowNetDetailCard = !_cfg.ShowNetDetailCard; break;
            case "hw_info": _cfg.ShowHwInfoCard = !_cfg.ShowHwInfoCard; break;
            case "low_battery":
                _cfg.LowBatteryAlarm = !_cfg.LowBatteryAlarm;
                _lowBatteryNotified.Clear();
                _lastBatterySnapTime = DateTime.MinValue;
                break;
            default: return;
        }
        _save();
        SyncSettingsUi();
        if (tag == "periph") UpdatePeripheralUi(true);
        if (tag == "fan") RefreshFromLatest(true);
        if (tag == "low_battery" && _cfg.LowBatteryAlarm) CheckLowBatteryAlerts();
        ScheduleReposition();
    }

    private void SetFullDash_Click(object sender, RoutedEventArgs e)
    {
        _cfg.FullscreenDashboard = !_cfg.FullscreenDashboard;
        _save();
        SyncSettingsUi();
        try { SetDashboard(_cfg.FullscreenDashboard); } catch { }
    }

    private void SetDashClickThrough_Click(object sender, RoutedEventArgs e)
    {
        _cfg.DashboardClickThrough = !_cfg.DashboardClickThrough;
        _save();
        try { _dashboard?.SetClickThrough(_cfg.DashboardClickThrough); } catch { }
        SyncSettingsUi();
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
                    _dashboard.SetClickThrough(_cfg.DashboardClickThrough);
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

    private void CheckLowBatteryAlerts()
    {
        if (!_cfg.LowBatteryAlarm) return;
        if (_periph == null) return;
        PeripheralSnapshot p;
        try { p = _periph.Current; } catch { return; }
        if (p == null || p.Time == _lastBatterySnapTime) return;
        _lastBatterySnapTime = p.Time;
        if (p.Devices == null || p.Devices.Count == 0) return;

        var low = new List<string>();
        foreach (var d in p.Devices)
        {
            if (!d.Battery.HasValue) continue;
            double b = d.Battery.Value;
            string key = !string.IsNullOrWhiteSpace(d.Key) ? d.Key : (d.Name ?? "");
            if (string.IsNullOrWhiteSpace(key)) continue;
            if (d.Charging || b > 25)
            {
                _lowBatteryNotified.Remove(key);
                continue;
            }
            if (b > 20) continue;
            if (!_lowBatteryNotified.Add(key)) continue;
            PeripheralOverride ov = null;
            if (_cfg.PeripheralOverrides != null && !string.IsNullOrEmpty(d.Key))
                _cfg.PeripheralOverrides.TryGetValue(d.Key, out ov);
            string name = ov != null && !string.IsNullOrWhiteSpace(ov.Name) ? ov.Name.Trim() : (string.IsNullOrWhiteSpace(d.Name) ? "外设" : d.Name);
            low.Add($"{name} {Math.Round(b)}%");
        }
        if (low.Count > 0)
        {
            try { Notify?.Invoke("外设低电量", string.Join("、", low) + " 电量偏低，请及时充电。"); } catch { }
        }
    }

    private void UpdatePeripheralUi(bool force = false)
    {
        bool showCard = CardShown("periph", _cfg.ShowPeripheralCard);
        if (PeriphCard != null)
        {
            PeriphCard.Visibility = showCard ? Visibility.Visible : Visibility.Collapsed;
            PeriphCard.Opacity = _hiddenCards.Contains("periph") && _revealHidden ? 0.55 : 1.0;
        }
        if (!showCard) return;
        if (_periph == null) return;
        PeripheralSnapshot p;
        try { p = _periph.Current; } catch { return; }
        if (p == null) return;

        ApplyPeripheralEditUi();
        _cfg.PeripheralOverrides ??= new();
        string sig = (_periphEditMode ? "edit|" : "view|") + p.Summary + "|" + string.Join("|", (p.Devices ?? new List<PeripheralInfo>()).Select(d =>
        {
            PeripheralOverride ov = null;
            if (!string.IsNullOrEmpty(d.Key)) _cfg.PeripheralOverrides.TryGetValue(d.Key, out ov);
            return $"{d.Key}\u0001{d.Name}\u0001{d.Kind}\u0001{d.Connection}\u0001{d.Battery}\u0001{d.Charging}\u0001{ov?.Name}\u0001{ov?.Kind}\u0001{ov?.Connection}";
        }));
        if (!force && sig == _periphUiSig) return;
        _periphUiSig = sig;

        string summaryText = _periphEditMode ? "点击要编辑的外设" : p.Summary;
        if (TxtPeriphSummary.Text != summaryText) TxtPeriphSummary.Text = summaryText;
        PeriphList.Children.Clear();
        if (p.Devices == null || p.Devices.Count == 0) return;

        Brush subBrush = PeriphSubBrush;
        Brush dimBrush = PeriphDimBrush;
        Brush nameBrush = PeriphNameBrush;
        foreach (var d in p.Devices)
        {
            PeripheralOverride ov = null;
            if (!string.IsNullOrEmpty(d.Key)) _cfg.PeripheralOverrides.TryGetValue(d.Key, out ov);
            string dispName = ov != null && !string.IsNullOrWhiteSpace(ov.Name) ? ov.Name.Trim() : (string.IsNullOrWhiteSpace(d.Name) ? "外设" : d.Name);
            string dispKind = ov != null && !string.IsNullOrWhiteSpace(ov.Kind) ? ov.Kind.Trim() : (string.IsNullOrWhiteSpace(d.Kind) ? "其他" : d.Kind);
            if (dispKind == "外设") dispKind = "其他";
            if (dispKind == "麦克风") dispKind = "麦克";
            string dispConn = ov != null && !string.IsNullOrWhiteSpace(ov.Connection) ? ov.Connection.Trim() : (d.Connection ?? "");
            bool customized = ov != null &&
                ((!string.IsNullOrWhiteSpace(ov.Name) && !string.Equals(ov.Name.Trim(), d.Name, StringComparison.Ordinal)) ||
                 (!string.IsNullOrWhiteSpace(ov.Kind) && !string.Equals(ov.Kind.Trim(), d.Kind, StringComparison.Ordinal)) ||
                 (!string.IsNullOrWhiteSpace(ov.Connection) && !string.Equals(ov.Connection.Trim(), d.Connection, StringComparison.Ordinal)));

            string tip = $"{dispName} · {dispKind} · {dispConn} · {d.BatteryText}";
            if (customized) tip += $"\n自动识别：{d.Name} · {d.Kind} · {d.Connection}";
            if (_periphEditMode) tip = "点击编辑 " + tip;
            else tip += "\n点右上角编辑按钮可修改名称 / 类型 / 连接方式";
            var row = new Grid { Height = 24 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });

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
                "2.4G" => PeriphConn2gBrush,
                "蓝牙" => PeriphConnBtBrush,
                "无线" => PeriphConnWirelessBrush,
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
            if (d.Charging) batBrush = PeriphBatChargeBrush;
            else if (d.Battery.HasValue && d.Battery.Value <= 20) batBrush = PeriphBatLowBrush;
            else if (d.Battery.HasValue && d.Battery.Value <= 40) batBrush = PeriphBatMidBrush;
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

            var rowBorder = new Border
            {
                Child = row,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(4, 0, 4, 0),
                Background = _periphEditMode ? PeriphEditRowBrush : Brushes.Transparent,
                Cursor = _periphEditMode ? Cursors.Hand : Cursors.Arrow,
                ToolTip = tip,
                Tag = d
            };
            if (_periphEditMode)
            {
                rowBorder.MouseEnter += (_, __) => { if (_periphEditMode) rowBorder.Background = PeriphEditHoverBrush; };
                rowBorder.MouseLeave += (_, __) => { if (_periphEditMode) rowBorder.Background = PeriphEditRowBrush; };
                rowBorder.MouseLeftButtonUp += PeriphRow_Click;
            }
            PeriphList.Children.Add(rowBorder);
        }
    }

    private void ApplyPeripheralEditUi()
    {
        if (BtnPeriphEditMode == null) return;
        if (_periphEditMode)
        {
            BtnPeriphEditMode.Background = UiPalette.Accent;
            BtnPeriphEditMode.Foreground = UiPalette.Frozen("#FFFFFF");
            BtnPeriphEditMode.ToolTip = "退出外设编辑模式";
        }
        else
        {
            BtnPeriphEditMode.ClearValue(Button.BackgroundProperty);
            BtnPeriphEditMode.ClearValue(Button.ForegroundProperty);
            BtnPeriphEditMode.ToolTip = "进入外设编辑模式（名称 / 类型 / 连接方式）";
        }
    }

    private void BtnPeriphEditMode_Click(object sender, RoutedEventArgs e)
    {
        _periphEditMode = !_periphEditMode;
        _periphUiSig = "";
        UpdatePeripheralUi(true);
    }

    private async void BtnPeriphRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (_periph == null || _periphRefreshing) return;
        _periphRefreshing = true;
        BtnPeriphRefresh.IsEnabled = false;
        DateTime before = DateTime.MinValue;
        try { before = _periph.Current?.Time ?? DateTime.MinValue; } catch { }
        TxtPeriphSummary.Text = "正在刷新外设…";
        try { _periph.RefreshNow(); } catch { }
        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(150);
            try
            {
                var cur = _periph.Current;
                if (cur != null && cur.Time != before) break;
            }
            catch { break; }
        }
        _periphUiSig = "";
        BtnPeriphRefresh.IsEnabled = true;
        _periphRefreshing = false;
        UpdatePeripheralUi(true);
    }

    private void PeriphRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (!_periphEditMode) return;
        if (sender is not Border b || b.Tag is not PeripheralInfo d) return;
        e.Handled = true;
        _periphEditMode = false;
        OpenPeripheralEditDialog(d);
    }

    private void OpenPeripheralEditDialog(PeripheralInfo d)
    {
        string key = d.Key ?? "";
        _cfg.PeripheralOverrides ??= new();
        _cfg.PeripheralOverrides.TryGetValue(key, out var ov);
        var dlg = new PeripheralEditDialog(d, ov) { Owner = this };
        if (dlg.ShowDialog() != true)
        {
            _periphUiSig = "";
            UpdatePeripheralUi(true);
            return;
        }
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
        return PeripheralIcons.CreateKind(kind);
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

    private void UpdateAutoStartButton()
    {
        if (BtnSetAutoStart == null) return;
        bool on = false;
        try { on = Autostart.IsEnabled(); } catch { }
        BtnSetAutoStart.Content = on ? "开机自启 开" : "开机自启 关";
        SetChipActive(BtnSetAutoStart, on);
    }

    
    
    private void SetAutoStart_Click(object sender, RoutedEventArgs e)
    {
        bool cur = Autostart.IsEnabled();
        bool ok = Autostart.SetEnabled(!cur);
        if (!ok) Notify?.Invoke("HubSMX 开机自启", "设置开机自启失败，请确认程序以管理员身份运行。");
        else Notify?.Invoke("HubSMX 开机自启", !cur ? "已开启：登录 Windows 后自动在托盘运行。" : "已关闭开机自启。");
        UpdateAutoStartButton();
    }

    private void BtnSetPath_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = AppContext.BaseDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            if (!System.IO.Directory.Exists(dir)) return;
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{dir}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Notify?.Invoke("HubSMX 软件路径", "打开安装目录失败：" + ex.Message);
        }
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
        // 保留当前已选预设，等用户点“保存预设”再把当前曲线写回该作用域的预设
        _svc.ResetCurveState(id);
        UpdateCurveLive(ui, cc);
        SyncCurveSelection(ui);
        string activeKey = _svc.GetActivePreset(id);
        foreach (var kv in _presetButtons) SetChipActive(kv.Value, kv.Key == activeKey);
        _save();
        _svc.Kick();
    }

    private void OnCurveSourceChanged(string id, string key)
    {
        if (id == GlobalFanId && key != TempSources.GlobalKey) return;
        var cc = _svc.GetConfig(id);
        cc.TempSource = key;
        cc.Mode = FanMode.Curve;
        _svc.ResetCurveState(id);
        _save();
        _svc.Kick();
        RefreshFromLatest(true);
    }

    private static bool CurvePointsEqual(IReadOnlyList<CurvePoint> a, IReadOnlyList<CurvePoint> b)
    {
        if (a == null || b == null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (Math.Abs(a[i].T - b[i].T) > 0.01 || Math.Abs(a[i].P - b[i].P) > 0.01)
                return false;
        }
        return true;
    }

    private void UpdateSavePresetButton(ChannelUi ui, ChannelConfig cc)
    {
        if (ui?.BtnSavePreset == null) return;
        string scope = ui.Id ?? "";
        bool global = scope == GlobalFanId;
        string key = _svc.GetActivePreset(scope);
        bool hasPreset = !string.IsNullOrEmpty(key);
        bool dirty = hasPreset && cc?.Points != null && !CurvePointsEqual(cc.Points, _svc.GetPresetPoints(key, scope));
        ui.BtnSavePreset.IsEnabled = dirty;
        ui.BtnSavePreset.Background = dirty ? UiPalette.AccentDeep : UiPalette.ChipBg;
        ui.BtnSavePreset.Foreground = dirty ? Brushes.White : UiPalette.Dim;
        ui.BtnSavePreset.Opacity = dirty ? 1 : 0.55;
        string scopeLabel = global ? "全局" : "当前风扇";
        ui.BtnSavePreset.ToolTip = !hasPreset
            ? "先点击静音 / 低速 / 高速预设，再拖动曲线后保存"
            : dirty
                ? $"把当前曲线保存到{scopeLabel}「{CurvePresets.Label(key)}」预设" + (global ? "，并应用到全部风扇" : "")
                : $"当前曲线与{scopeLabel}「{CurvePresets.Label(key)}」预设一致";
    }

    private void SaveCurrentCurveToPreset(string id)
    {
        string key = _svc.GetActivePreset(id);
        if (string.IsNullOrEmpty(key)) return;
        var cc = _svc.GetConfig(id);
        if (cc?.Points == null || cc.Points.Count < 2) return;
        if (id == GlobalFanId) _svc.SaveGlobalPreset(key, cc.Points);
        else _svc.SaveChannelPreset(id, key, cc.Points);
        _save();
        RefreshFromLatest(true);
    }

    private void UpdateCurveLive(ChannelUi ui, ChannelConfig cc)
    {
        if (ui?.Graph == null || cc == null) return;
        string scope = ui.Id ?? "";
        bool global = scope == GlobalFanId;
        var pts = cc.Points ?? _svc.GetPresetPoints("low", scope);
        if (!ReferenceEquals(ui.Graph.Points, pts))
        {
            ui.Graph.Points = pts;
            ui.Graph.InvalidateVisual();
        }
        var s = _svc.Latest;
        double? t = null;
        double? pwm = null;
        if (global)
        {
            double? cpuT = null, gpuT = null;
            if (s != null)
            {
                s.TempsByKey.TryGetValue("cpu.package", out cpuT);
                s.TempsByKey.TryGetValue("gpu.core", out gpuT);
            }
            t = cpuT.HasValue && gpuT.HasValue ? Math.Max(cpuT.Value, gpuT.Value) : cpuT ?? gpuT;
            pwm = t.HasValue ? Math.Clamp(Math.Round(CurveMath.Eval(pts, t.Value)), 0, 100) : null;
            ui.Graph.LiveTemp = cpuT;
            ui.Graph.LivePwm = cpuT.HasValue ? Math.Clamp(Math.Round(CurveMath.Eval(pts, cpuT.Value)), 0, 100) : null;
            ui.Graph.LiveColor = UiPalette.Accent;
            ui.Graph.LiveTemp2 = gpuT;
            ui.Graph.LivePwm2 = gpuT.HasValue ? Math.Clamp(Math.Round(CurveMath.Eval(pts, gpuT.Value)), 0, 100) : null;
            ui.Graph.LiveColor2 = UiPalette.Ok;
            if (ui.TxtGlobalTemps != null)
            {
                ui.TxtGlobalTemps.Visibility = Visibility.Visible;
                ui.TxtGlobalTemps.Text = $"CPU 封装 {(cpuT.HasValue ? $"{cpuT.Value:0}℃" : "--")} · 显卡核心 {(gpuT.HasValue ? $"{gpuT.Value:0}℃" : "--")} · 按较高温控制";
            }
        }
        else
        {
            t = s != null && cc.TempSource != null && s.TempsByKey.TryGetValue(cc.TempSource, out var tv) ? tv : null;
            pwm = t.HasValue ? Math.Clamp(Math.Round(CurveMath.Eval(pts, t.Value)), 0, 100) : null;
            ui.Graph.LiveTemp = t;
            ui.Graph.LivePwm = pwm;
            ui.Graph.LiveColor = UiPalette.Warn;
            ui.Graph.LiveTemp2 = null;
            ui.Graph.LivePwm2 = null;
            if (ui.TxtGlobalTemps != null) ui.TxtGlobalTemps.Visibility = Visibility.Collapsed;
        }
        ui.Graph.InvalidateVisual();
        var curV = s?.Channels?.FirstOrDefault(c => c.Id == ui.Id);
        foreach (var kv in ui.SrcButtons)
        {
            bool allowed = global ? kv.Key == TempSources.GlobalKey : (curV == null || TempSources.AllowedForKind(curV.Kind, kv.Key));
            kv.Value.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;
            if (allowed) SetChipActive(kv.Value, kv.Key == (global ? TempSources.GlobalKey : cc.TempSource));
        }
        ui.TxtCurveLive.Text = t.HasValue
            ? $"当前 {TempSources.Label(global ? TempSources.GlobalKey : cc.TempSource)} {t.Value:0}℃ → 目标占空比 {pwm:0}%（实时生效）"
            : "等待温度数据…拖动圆点：横轴 30–95℃，纵轴 0–100%";
        UpdateSavePresetButton(ui, cc);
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
