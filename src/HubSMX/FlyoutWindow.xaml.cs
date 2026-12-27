using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
        public TextBlock TxtName, TxtRpm, TxtPwm, BadgeText, TxtManualVal;
        public Border Badge;
        public Button ChipAuto, ChipManual, ChipCurve;
        public PwmSlider Slider;
        public Sparkline Spark;
        public FrameworkElement AutoCtx, ManualCtx, CurveCtx;
        // 内嵌在主面板里的曲线编辑器（每个风扇卡一套）
        public StackPanel CurvePanel;
        public CurveGraph Graph;
        public TextBlock TxtCurveLive, TxtTuneSum;
        public TextBox EdT, EdP;
        public Button BtnAdv, BtnDel;
        public StackPanel AdvPanel;
        public readonly Dictionary<string, Button> SrcButtons = new();
        public readonly Dictionary<string, Button> TplButtons = new();
        public readonly Dictionary<string, Button> TuneButtons = new();
    }

    private readonly FanService _svc;
    private readonly AppConfig _cfg;
    private readonly Action _save;
    private readonly Action _exit;
    private readonly Dictionary<string, ChannelUi> _cards = new();
    private readonly DispatcherTimer _uiTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private DispatcherTimer _hoverShowTimer;
    private readonly Dictionary<int, Button> _pollButtons = new();
    private readonly Dictionary<string, Button> _presetButtons = new();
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
    private bool _brightSyncing;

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

        try { TxtVersion.Text = "v" + (typeof(FlyoutWindow).Assembly.GetName().Version?.ToString(3) ?? "1.0.0"); } catch { }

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

        InitSettingsUi();
        InitBrightnessUi();
        UpdateTitleButtons();

        // 自适应窗口最大高度 = 工作区高度留边；若上次手动拉高过，则恢复为手动高度
        try
        {
            double waH = SystemParameters.WorkArea.Height;
            MaxHeight = Math.Max(480, waH - 24);
            if (_cfg.WindowHeight > 40) ApplyManualHeight(_cfg.WindowHeight);
        }
        catch { }

        _uiTimer.Tick += (_, __) =>
        {
            UiTicks++;
            try { if (IsVisible) RefreshFromLatest(false); }
            catch (Exception ex) { LastUiError = ex.ToString(); }
        };
        _hideTimer.Tick += OnHideTimerTick;
        MouseEnter += (_, __) => { _isInside = true; _lastInside = DateTime.Now; };
        MouseLeave += (_, __) => { _isInside = false; _lastInside = DateTime.Now; };
        Deactivated += (_, __) => { if (!_cfg.Pinned) _lastInside = DateTime.Now; };
        SizeChanged += (_, __) => { if (IsVisible && !_userMoved) PositionNearTray(); };
        Closing += OnWindowClosing;
    }

    // ---------- 显示与隐藏 ----------

    public void ShowFlyout(bool activate)
    {
        if (!IsVisible)
        {
            _userMoved = false;
            Opacity = 0;
            // 悬停展开时不要抢焦点：抢焦点会触发 Deactivated 并把系统托盘提示关掉，导致面板被反复收起/弹出
            ShowActivated = activate;
            Show();
            UpdateLayout();
            PositionNearTray();
            Opacity = 1;
            ScheduleReposition();
        }
        else
        {
            if (!_userMoved) PositionNearTray();
        }
        if (activate)
        {
            Activate();
            Topmost = true;
        }
        _lastInside = DateTime.Now;
        _graceUntil = DateTime.Now.AddMilliseconds(activate ? 1600 : 500);
        RefreshFromLatest(true);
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
    }

    public void CloseForExit()
    {
        _reallyClose = true;
        try { _brightTimer.Stop(); } catch { }
        try { SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; } catch { }
        try { _brightness?.Dispose(); } catch { }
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
                RefreshFromLatest(true);
                if (_cards.TryGetValue(first.Id, out var ui0) && ui0.AdvPanel.Visibility != Visibility.Visible)
                    ToggleAdv(ui0);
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
    }

    public void NotifyTrayHover()
    {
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
                if (!IsVisible && _cfg.HoverOpen && (DateTime.Now - _lastTrayHover).TotalMilliseconds < 800)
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

    private void PositionNearTray()
    {
        try
        {
            var wa = SystemParameters.WorkArea;
            double h = ActualHeight > 0 ? ActualHeight : 600;
            double left = wa.Right - Width - 8;
            // 任务栏信息条已真正嵌入任务栏内部（工作区下方），面板只需在工作区底部留一点边距
            double bottomPad = 8;
            double top = wa.Bottom - h - bottomPad;
            if (top < 8) top = 8;
            if (left < 8) left = 8;
            Left = left;
            Top = top;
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
        Dispatcher.BeginInvoke(new Action(() =>
        {
            UpdateLayout();
            if (IsVisible && !_userMoved) PositionNearTray();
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

        SetTempTile(s.CpuTemp, TxtCpuTemp, BarCpu, SparkCpu, s.CpuTempHistory);
        TxtCpuSub.Text = JoinDot(
            s.CpuLoad.HasValue ? $"负载 {s.CpuLoad.Value:0}%" : null,
            s.CpuPower.HasValue ? $"{s.CpuPower.Value:0} W" : null);

        SetTempTile(s.GpuTemp, TxtGpuTemp, BarGpu, SparkGpu, s.GpuTempHistory);
        TxtGpuSub.Text = JoinDot(
            s.GpuHotspot.HasValue ? $"热点 {s.GpuHotspot.Value:0}°" : null,
            s.GpuPower.HasValue ? $"{s.GpuPower.Value:0} W" : null);

        var parts = new List<string>();
        if (s.MbSystemTemp.HasValue) parts.Add($"主板 {s.MbSystemTemp.Value:0}°");
        if (s.VrmTemp.HasValue) parts.Add($"VRM {s.VrmTemp.Value:0}°");
        if (s.PchTemp.HasValue) parts.Add($"PCH {s.PchTemp.Value:0}°");
        if (s.MemTemp.HasValue) parts.Add($"内存 {s.MemTemp.Value:0}°");
        if (s.MemUsedPct.HasValue) parts.Add($"内存占用 {s.MemUsedPct.Value:0}%");
        TxtSensors.Text = parts.Count > 0 ? string.Join("  ·  ", parts) : "未检测到主板附加传感器";

        ChartTemp.Set(s.CpuTrend, s.GpuTrend);

        AlarmBar.Visibility = s.AlarmActive ? Visibility.Visible : Visibility.Collapsed;
        if (s.AlarmActive) TxtAlarm.Text = "高温保护：" + s.AlarmText;

        // 加速按钮：直接读服务实时状态，点完立刻反馈倒计时
        bool boostOn = _svc.BoostActive;
        if (boostOn)
        {
            int rem = _svc.BoostRemainingSec;
            BtnPBoost.Content = $"加速 {rem / 60:00}:{rem % 60:00}";
            SetChipActive(BtnPBoost, true);
            BtnPBoost.ToolTip = "正在全速加速，点击提前结束并恢复原设置";
        }
        else
        {
            BtnPBoost.Content = "全速15分";
            SetChipActive(BtnPBoost, false);
            BtnPBoost.ToolTip = "全速吹 15 分钟后自动恢复原来的设置";
        }

        bool hasAnyControl = false;
        foreach (var v in s.Channels)
        {
            if (v.CanControl) hasAnyControl = true;
            if (!_cards.TryGetValue(v.Id, out var ui))
            {
                ui = BuildCard(v);
                _cards[v.Id] = ui;
                FanList.Children.Add(ui.Card);
            }
            UpdateCard(ui, v);
            bool show = v.Kind == "cpu" || v.Kind == "gpu" || v.HasFan || _cfg.Expanded;
            ui.Card.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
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
            if (s.SceneActive) st += " · 场景:" + s.SceneText;
            if (_cfg.LogCsv) st += " · 记录中";
            TxtStatus.Text = st;
        }
    }

    private static string JoinDot(params string[] parts)
    {
        return string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));
    }

    private void SetTempTile(double? temp, TextBlock txt, MeterBar bar, Sparkline spark, double[] hist)
    {
        txt.Text = temp.HasValue ? temp.Value.ToString("0") : "--";
        txt.Foreground = UiPalette.TempBrush(temp);
        bar.Set(temp ?? 0, UiPalette.TempFill(temp));
        spark.Stroke = temp.HasValue && temp.Value >= 85 ? UiPalette.Hot : temp.HasValue && temp.Value >= 70 ? UiPalette.Warn : UiPalette.Accent;
        spark.Set(hist ?? Array.Empty<double>());
    }

    // ---------- 风扇卡片 ----------

    private ChannelUi BuildCard(ChannelView v)
    {
        var ui = new ChannelUi { Id = v.Id };
        var card = new Border
        {
            Style = (Style)FindResource("CardBorder"),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 8)
        };
        var sp = new StackPanel();
        card.Child = sp;

        // 第一行：名称 + 徽标 + 转速 + 占空比
        var row1 = new Grid();
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        ui.TxtName = new TextBlock { Text = v.Name, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = UiPalette.Text, VerticalAlignment = VerticalAlignment.Center };
        ui.Badge = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = UiPalette.ChipBg
        };
        ui.BadgeText = new TextBlock { Text = "自动", FontSize = 10, Foreground = UiPalette.Sub };
        ui.Badge.Child = ui.BadgeText;
        left.Children.Add(ui.TxtName);
        left.Children.Add(ui.Badge);
        Grid.SetColumn(left, 0);
        row1.Children.Add(left);

        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        ui.TxtRpm = new TextBlock { Text = "--", FontSize = 19, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"), Foreground = UiPalette.Text, VerticalAlignment = VerticalAlignment.Bottom };
        var unit = new TextBlock { Text = "RPM", FontSize = 9, Foreground = UiPalette.Dim, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(3, 0, 0, 3) };
        ui.TxtPwm = new TextBlock { Text = "—", FontSize = 11.5, Foreground = UiPalette.Sub, Width = 42, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        right.Children.Add(ui.TxtRpm);
        right.Children.Add(unit);
        right.Children.Add(ui.TxtPwm);
        Grid.SetColumn(right, 1);
        row1.Children.Add(right);
        sp.Children.Add(row1);

        // 第二行：模式切换 + 上下文
        var row2 = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var chips = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        Button MakeModeChip(string text, FanMode m)
        {
            var b = new Button
            {
                Content = text,
                Style = (Style)FindResource("ChipBtn"),
                Height = 22,
                FontSize = 10.5,
                Padding = new Thickness(9, 0, 9, 0),
                Margin = new Thickness(0, 0, 4, 0)
            };
            b.Click += (_, __) => OnModeClicked(v.Id, m);
            return b;
        }

        ui.ChipAuto = MakeModeChip("自动", FanMode.Auto);
        ui.ChipManual = MakeModeChip("手动", FanMode.Manual);
        ui.ChipCurve = MakeModeChip("曲线", FanMode.Curve);
        chips.Children.Add(ui.ChipAuto);
        chips.Children.Add(ui.ChipManual);
        chips.Children.Add(ui.ChipCurve);
        Grid.SetColumn(chips, 0);
        row2.Children.Add(chips);

        var dyn = new Grid { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        Grid.SetColumn(dyn, 1);
        row2.Children.Add(dyn);

        ui.AutoCtx = new TextBlock
        {
            Text = "跟随 BIOS / 驱动自动",
            FontSize = 10.5,
            Foreground = UiPalette.Dim,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        dyn.Children.Add(ui.AutoCtx);

        var mg = new Grid();
        mg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ui.Slider = new PwmSlider { Min = v.MinPwm, Max = v.MaxPwm, Value = Math.Clamp(45, v.MinPwm, v.MaxPwm), Height = 24 };
        ui.TxtManualVal = new TextBlock { Text = "45%", FontSize = 11, Foreground = UiPalette.Accent, Width = 36, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        string cid = v.Id;
        ui.Slider.ValueChanged += val => OnManualChanged(cid, val, ui);
        mg.Children.Add(ui.Slider);
        Grid.SetColumn(ui.TxtManualVal, 1);
        mg.Children.Add(ui.TxtManualVal);
        ui.ManualCtx = mg;
        dyn.Children.Add(ui.ManualCtx);

        // 曲线模式：第二行右侧只放一句提示，完整曲线编辑器内嵌在卡片下方
        ui.CurveCtx = new TextBlock
        {
            Text = "拖动圆点即可调节 · 实时生效",
            FontSize = 10.5,
            Foreground = UiPalette.Dim,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        dyn.Children.Add(ui.CurveCtx);

        sp.Children.Add(row2);

        // ---- 内嵌曲线编辑器（在卡片里，切到“曲线”模式后直接出现在第一页）----
        var ep = new StackPanel { Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };

        var srcWrap = new WrapPanel();
        foreach (var (key, label) in TempSources.All)
        {
            var sb = new Button
            {
                Content = label,
                Style = (Style)FindResource("ChipBtn"),
                Height = 21,
                FontSize = 10,
                Padding = new Thickness(8, 0, 8, 0),
                Margin = new Thickness(0, 0, 5, 5),
                Tag = key
            };
            string k = key;
            sb.Click += (_, __) => OnCurveSourceChanged(cid, k);
            ui.SrcButtons[key] = sb;
            srcWrap.Children.Add(sb);
        }
        ep.Children.Add(srcWrap);

        ui.Graph = new CurveGraph { Height = 196, Margin = new Thickness(0, 2, 0, 0) };
        ui.Graph.PointsChanged += () => OnCurveDragged(cid, ui);
        ui.Graph.SelectionChanged += () => SyncCurveSelection(ui);
        ep.Children.Add(ui.Graph);

        // 选中点精确编辑行
        var selRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 6, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        selRow.Children.Add(new TextBlock { Text = "选中点", FontSize = 10, Foreground = UiPalette.Sub, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        TextBox MakeNumBox()
        {
            return new TextBox
            {
                Width = 44,
                Height = 22,
                FontSize = 11,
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
        selRow.Children.Add(new TextBlock { Text = "°C", FontSize = 10, Foreground = UiPalette.Sub, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 8, 0) });
        selRow.Children.Add(ui.EdP);
        selRow.Children.Add(new TextBlock { Text = "%", FontSize = 10, Foreground = UiPalette.Sub, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 8, 0) });
        ui.BtnDel = new Button
        {
            Content = "删除点",
            Style = (Style)FindResource("ChipBtn"),
            Height = 21,
            FontSize = 10,
            Padding = new Thickness(8, 0, 8, 0),
            Foreground = UiPalette.Sub
        };
        ui.BtnDel.Click += (_, __) =>
        {
            if (ui.Graph.RemoveSelected())
            {
                _svc.ResetCurveState(cid);
                SyncCurveSelection(ui);
            }
        };
        selRow.Children.Add(ui.BtnDel);
        selRow.Children.Add(new TextBlock { Text = "· 点空白加点 · 右键删点 · Ctrl 微调 · Shift 锁轴", FontSize = 9.5, Foreground = UiPalette.Dim, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        ep.Children.Add(selRow);

        ui.EdT.LostFocus += (_, __) => CommitCurveEdit(cid, ui, true);
        ui.EdP.LostFocus += (_, __) => CommitCurveEdit(cid, ui, false);
        ui.EdT.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitCurveEdit(cid, ui, true); e.Handled = true; } };
        ui.EdP.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitCurveEdit(cid, ui, false); e.Handled = true; } };

        ui.TxtCurveLive = new TextBlock { Text = "拖动圆点调节：横轴 30–95°C，纵轴 0–100%", FontSize = 10, Foreground = UiPalette.Sub, Margin = new Thickness(2, 5, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        ep.Children.Add(ui.TxtCurveLive);

        var tplRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        foreach (var (key, label) in CurvePresets.All)
        {
            var tb = new Button
            {
                Content = label + "模板",
                Style = (Style)FindResource("ChipBtn"),
                Height = 22,
                FontSize = 10,
                Padding = new Thickness(9, 0, 9, 0),
                Margin = new Thickness(0, 0, 6, 0),
                Tag = key
            };
            string k = key;
            tb.Click += (_, __) => OnCurveTemplateClicked(cid, ui, k);
            ui.TplButtons[key] = tb;
            tplRow.Children.Add(tb);
        }
        tplRow.Children.Add(new TextBlock { Text = "改完即生效并自动保存", FontSize = 9.5, Foreground = UiPalette.Dim, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) });
        ep.Children.Add(tplRow);

        // 高级调校（折叠）：迟滞 / 响应时间 / 步进 / 起转 / 停转 / 最低 / 回避区间
        var advRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        ui.BtnAdv = new Button
        {
            Content = "高级调校 ▾",
            Style = (Style)FindResource("ChipBtn"),
            Height = 22,
            FontSize = 10,
            Padding = new Thickness(9, 0, 9, 0)
        };
        ui.BtnAdv.Click += (_, __) => ToggleAdv(ui);
        advRow.Children.Add(ui.BtnAdv);
        ui.TxtTuneSum = new TextBlock { Text = "", FontSize = 9.5, Foreground = UiPalette.Dim, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        advRow.Children.Add(ui.TxtTuneSum);
        ep.Children.Add(advRow);

        ui.AdvPanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 2, 0, 0) };
        var advWrap = new WrapPanel();
        foreach (var (key, _, _) in TuneDefs)
        {
            var tb = new Button
            {
                Style = (Style)FindResource("ChipBtn"),
                Height = 21,
                FontSize = 10,
                Padding = new Thickness(8, 0, 8, 0),
                Margin = new Thickness(0, 0, 5, 5),
                Tag = key
            };
            string k = key;
            tb.Click += (_, __) => OnTuneClicked(cid, ui, k);
            ui.TuneButtons[key] = tb;
            advWrap.Children.Add(tb);
        }
        ui.AdvPanel.Children.Add(advWrap);
        ui.AdvPanel.Children.Add(new TextBlock
        {
            Text = "点按钮循环切换：迟滞/响应/步进防抖；起转把停转风扇踢起来；停转低于此值归 0%；最低为硬下限；回避区间自动跳过共振占空比",
            FontSize = 9,
            Foreground = UiPalette.Dim,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 2)
        });
        ep.Children.Add(ui.AdvPanel);

        ui.CurvePanel = ep;
        sp.Children.Add(ep);

        ui.Spark = new Sparkline { Height = 18, Margin = new Thickness(0, 5, 0, 0), Stroke = UiPalette.Accent, FixedMin = 0 };
        sp.Children.Add(ui.Spark);

        ui.Card = card;
        return ui;
    }

    private void UpdateCard(ChannelUi ui, ChannelView v)
    {
        var cc = _svc.GetConfig(v.Id);
        bool noFan = !v.HasFan;
        // 模式与转速无关，直接读实时配置，点击后立即反馈，不必等下一轮采样快照
        var mode = cc.Mode;

        ui.TxtName.Text = v.Name;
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
        else if (mode == FanMode.Manual)
        {
            ui.Badge.Background = UiPalette.AccentSoft;
            ui.BadgeText.Text = "手动";
            ui.BadgeText.Foreground = UiPalette.Accent;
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

        SetChipActive(ui.ChipAuto, mode == FanMode.Auto);
        SetChipActive(ui.ChipManual, mode == FanMode.Manual);
        SetChipActive(ui.ChipCurve, mode == FanMode.Curve);

        ui.AutoCtx.Visibility = mode == FanMode.Auto ? Visibility.Visible : Visibility.Collapsed;
        ui.ManualCtx.Visibility = mode == FanMode.Manual ? Visibility.Visible : Visibility.Collapsed;
        ui.CurveCtx.Visibility = mode == FanMode.Curve ? Visibility.Visible : Visibility.Collapsed;
        ui.CurvePanel.Visibility = mode == FanMode.Curve ? Visibility.Visible : Visibility.Collapsed;

        if (mode == FanMode.Manual)
        {
            ui.Slider.Min = Math.Max(v.MinPwm, Math.Max(0, Math.Min(100, cc.MinPct)));
            ui.Slider.Max = v.MaxPwm;
            double pv = Math.Clamp(Math.Round(cc.ManualPwm), ui.Slider.Min, v.MaxPwm);
            if (Math.Abs(ui.Slider.Value - pv) > 0.01)
            {
                ui.Slider.Value = pv;
                ui.Slider.InvalidateVisual();
            }
            ui.TxtManualVal.Text = $"{pv:0}%";
        }
        else if (mode == FanMode.Curve)
        {
            if (cc.Points == null || cc.Points.Count < 2) cc.Points = CurvePresets.Get("balanced");
            if (!ReferenceEquals(ui.Graph.Points, cc.Points))
            {
                ui.Graph.Points = cc.Points;
                ui.Graph.SelectedIndex = -1;
                ui.Graph.InvalidateVisual();
            }
            ApplyTuneLabels(ui, cc);
            UpdateCurveLive(ui, cc);
            SyncCurveSelection(ui);
        }

        bool showSpark = v.HasFan && v.RpmHistory != null && v.RpmHistory.Length >= 2;
        ui.Spark.Visibility = showSpark ? Visibility.Visible : Visibility.Collapsed;
        if (showSpark) ui.Spark.Set(v.RpmHistory);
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
        _svc.CancelSceneOverride();
        var cc = _svc.GetConfig(id);
        var (mn, mx) = _svc.GetRange(id);
        cc.Mode = mode;
        if (mode == FanMode.Manual)
        {
            double cur = cc.ManualPwm <= 0.001 ? 45 : cc.ManualPwm;
            cc.ManualPwm = Math.Clamp(Math.Round(cur), mn, mx);
        }
        if (mode == FanMode.Curve && (cc.Points == null || cc.Points.Count < 2))
            cc.Points = CurvePresets.Get("balanced");
        if (mode == FanMode.Curve) _svc.ResetCurveState(id);
        _cfg.ActivePreset = "";
        _save();
        _svc.Kick();
        RefreshFromLatest(true);
    }

    private void OnManualChanged(string id, double val, ChannelUi ui)
    {
        _svc.CancelSceneOverride();
        var cc = _svc.GetConfig(id);
        var (mn, mx) = _svc.GetRange(id);
        cc.Mode = FanMode.Manual;
        cc.ManualPwm = Math.Clamp(val, mn, mx);
        _cfg.ActivePreset = "";
        ui.TxtManualVal.Text = $"{cc.ManualPwm:0}%";
        _save();
        _svc.Kick();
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

    private void Boost_Click(object sender, RoutedEventArgs e)
    {
        if (_svc.BoostActive)
        {
            _svc.CancelBoost();
        }
        else
        {
            _svc.StartBoost(15);
        }
        _save();
        RefreshFromLatest(true);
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

    private void BtnExit_Click(object sender, RoutedEventArgs e) => _exit();

    private void ShowPage(UIElement page)
    {
        PageSettings.Visibility = page == PageSettings ? Visibility.Visible : Visibility.Collapsed;
        MainPanel.Visibility = page == null ? Visibility.Visible : Visibility.Collapsed;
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
            TxtCpuLimit.Text = $"{v:0}°C";
            _save();
            _svc.Kick();
        };
        SlGpuLimit.ValueChanged += v =>
        {
            _cfg.GpuLimit = v;
            TxtGpuLimit.Text = $"{v:0}°C";
            _save();
            _svc.Kick();
        };

        _pollButtons[1000] = SetPoll1;
        _pollButtons[1500] = SetPoll15;
        _pollButtons[2000] = SetPoll2;
        _pollButtons[3000] = SetPoll3;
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

            // 尽量保持当前选择；否则优先主屏，再找第一个支持调节的显示器
            BrightnessMonitor pick = null;
            if (_brightCur != null) pick = monitors.FirstOrDefault(m => m.Id == _brightCur.Id);
            if (pick == null && !string.IsNullOrEmpty(_cfg.BrightnessMonitorId))
                pick = monitors.FirstOrDefault(m => m.Id == _cfg.BrightnessMonitorId);
            if (pick == null) pick = monitors.FirstOrDefault(m => m.IsPrimary && m.CanSet);
            if (pick == null) pick = monitors.FirstOrDefault(m => m.CanSet);
            if (pick == null) pick = monitors[0];
            bool changedMonitor = _brightCur == null || !ReferenceEquals(pick, _brightCur);
            _brightCur = pick;
            _brightPendingPercent = -1;
            _brightTimer.Stop();

            if (readHardware || changedMonitor)
            {
                try { _brightness.ReadCurrent(pick); } catch { }
            }

            SlBrightness.Visibility = Visibility.Visible;
            SlBrightness.Interactive = pick.CanSet;
            int shownPct = EffectiveBrightPercent(pick);
            _brightSyncing = true;
            SlBrightness.Value = shownPct;
            _brightSyncing = false;
            TxtBrightVal.Text = $"{shownPct}%";
            TxtBrightMonitor.Text = pick.Label;

            int supported = monitors.Count(m => m.CanSet);
            if (!pick.CanSet)
            {
                TxtBrightNote.Text = "该显示器不支持 DDC/CI 亮度调节";
                TxtBrightNote.Visibility = Visibility.Visible;
            }
            else if (supported == 0)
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
                foreach (var m in monitors)
                {
                    idx++;
                    var b = new Button
                    {
                        Content = m.CanSet ? $"显示器 {idx}" : $"显示器 {idx}（不支持）",
                        Style = (Style)FindResource("ChipBtn"),
                        Height = 22,
                        FontSize = 10,
                        Padding = new Thickness(8, 0, 8, 0),
                        Margin = new Thickness(0, 0, 4, 0),
                        Tag = m,
                        Focusable = false,
                        IsEnabled = true
                    };
                    SetChipActive(b, ReferenceEquals(m, pick));
                    b.Click += (s, __) =>
                    {
                        if (s is Button bb && bb.Tag is BrightnessMonitor mm)
                        {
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
        if (_brightCur == null || !_brightCur.CanSet) return;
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
        if (_brightCur == null || !_brightCur.CanSet) { _brightPendingPercent = -1; return; }
        if (_brightPendingPercent < 0) return;
        double pct = _brightPendingPercent;
        _brightPendingPercent = -1;
        bool ok = _brightness != null && _brightness.SetPercent(_brightCur, pct);
        _lastBrightWrite = DateTime.UtcNow;
        try { System.IO.File.AppendAllText(System.IO.Path.Combine(SettingsStore.DataDir, "bright.log"), $"{DateTime.Now:HH:mm:ss.fff} write pct={pct} ok={ok} stack={Environment.StackTrace.Split('\n')[2].Trim()}\n"); } catch { }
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
        if (_brightCur == null || _brightPendingPercent >= 0) return;
        if (_brightness == null || !_brightness.ReadCurrent(_brightCur)) return;
        int shown = EffectiveBrightPercent(_brightCur);
        _brightSyncing = true;
        SlBrightness.Value = shown;
        _brightSyncing = false;
        TxtBrightVal.Text = $"{shown}%";
    }

    private void SyncSettingsUi()
    {
        StyleToggle(SetHover, _cfg.HoverOpen);
        StyleToggle(SetStrip, _cfg.ShowTaskbarStrip);
        StyleToggle(SetAlarm, _cfg.AlarmEnabled);
        StyleToggle(SetCsv, _cfg.LogCsv);
        StyleToggle(SetScene, _cfg.SceneAuto);
        StyleToggle(SetAutoStart, Autostart.IsEnabled());
        StyleToggle(SetTrayPromote, _cfg.TrayPromoted);
        TxtCpuLimit.Text = $"{_cfg.CpuLimit:0}°C";
        TxtGpuLimit.Text = $"{_cfg.GpuLimit:0}°C";
        foreach (var kv in _pollButtons) SetChipActive(kv.Value, kv.Key == _cfg.PollMs);
        TxtCsvPath.Text = _cfg.LogCsv
            ? "日志目录：" + SettingsStore.LogDir
            : "日志目录（未开启）：" + SettingsStore.LogDir;
        TxtHwInfo.Text = "硬件：" + _svc.HwSummary;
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

    private void SetScene_Click(object sender, RoutedEventArgs e)
    {
        _cfg.SceneAuto = !_cfg.SceneAuto;
        _save();
        _svc.Kick();
        SyncSettingsUi();
        Notify?.Invoke("HubSMX 自动场景", _cfg.SceneAuto
            ? "已开启：检测到 3dsMax 等渲染软件或持续高负载 12 秒后自动切性能模式，结束后恢复原设置。"
            : "已关闭渲染自动模式。");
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
            case "hyst": return $"迟滞 {cc.Hysteresis:0}°";
            case "resp": return $"响应 {cc.ResponseSec:0}s";
            case "step": return cc.StepPct <= 0.5 || cc.StepPct >= 99.5 ? "步进 不限" : $"步进 {cc.StepPct:0}%";
            case "start": return cc.StartPct <= 0.5 ? "起转 关" : $"起转 {cc.StartPct:0}%";
            case "stop": return cc.StopPct <= 0.5 ? "停转 关" : $"停转 {cc.StopPct:0}%";
            case "min": return cc.MinPct <= 0.5 ? "最低 关" : $"最低 {cc.MinPct:0}%";
            case "avoid": return cc.AvoidHi > cc.AvoidLo + 0.4 && cc.AvoidHi > 0.5 ? $"回避 {cc.AvoidLo:0}-{cc.AvoidHi:0}%" : "回避 关";
            default: return "";
        }
    }

    private void ApplyTuneLabels(ChannelUi ui, ChannelConfig cc)
    {
        if (ui?.TuneButtons == null) return;
        foreach (var (key, label, _) in TuneDefs)
        {
            if (!ui.TuneButtons.TryGetValue(key, out var b)) continue;
            string text = TuneLabel(cc, key);
            if (!Equals(b.Content, text)) b.Content = text;
            bool on = key == "avoid"
                ? cc.AvoidHi > cc.AvoidLo + 0.4 && cc.AvoidHi > 0.5
                : Math.Abs(GetTune(cc, key)) > 0.01 && !(key == "step" && cc.StepPct >= 99.5);
            // 默认值（迟滞 2 / 响应 2 / 步进 10）不高亮，其余开启的参数高亮
            if (key == "hyst" && Math.Abs(cc.Hysteresis - 2) < 0.01) on = false;
            if (key == "resp" && Math.Abs(cc.ResponseSec - 2) < 0.01) on = false;
            if (key == "step" && Math.Abs(cc.StepPct - 10) < 0.01) on = false;
            SetChipActive(b, on);
        }
        string sum = $"迟滞 {cc.Hysteresis:0}° · 响应 {cc.ResponseSec:0}s · {TuneLabel(cc, "step")}";
        if (cc.StartPct > 0.5) sum += $" · {TuneLabel(cc, "start")}";
        if (cc.StopPct > 0.5) sum += $" · {TuneLabel(cc, "stop")}";
        if (cc.MinPct > 0.5) sum += $" · {TuneLabel(cc, "min")}";
        if (cc.AvoidHi > cc.AvoidLo + 0.4 && cc.AvoidHi > 0.5) sum += $" · {TuneLabel(cc, "avoid")}";
        if (ui.TxtTuneSum != null && !Equals(ui.TxtTuneSum.Text, sum)) ui.TxtTuneSum.Text = sum;
    }

    private static void ToggleAdv(ChannelUi ui)
    {
        bool show = ui.AdvPanel.Visibility != Visibility.Visible;
        ui.AdvPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ui.BtnAdv.Content = show ? "高级调校 ▴" : "高级调校 ▾";
    }

    private void OnTuneClicked(string id, ChannelUi ui, string key)
    {
        _svc.CancelSceneOverride();
        var cc = _svc.GetConfig(id);
        if (key == "avoid")
        {
            int idx = 0;
            for (int i = 0; i < AvoidBands.Length; i++)
                if (Math.Abs(AvoidBands[i].Lo - cc.AvoidLo) < 0.5 && Math.Abs(AvoidBands[i].Hi - cc.AvoidHi) < 0.5) { idx = i; break; }
            var next = AvoidBands[(idx + 1) % AvoidBands.Length];
            cc.AvoidLo = next.Lo;
            cc.AvoidHi = next.Hi;
        }
        else
        {
            var def = TuneDefs.FirstOrDefault(d => d.Key == key);
            if (def.Values == null) return;
            double cur = GetTune(cc, key);
            int idx = 0;
            for (int i = 0; i < def.Values.Length; i++)
                if (Math.Abs(def.Values[i] - cur) < 0.01) { idx = i; break; }
            SetTune(cc, key, def.Values[(idx + 1) % def.Values.Length]);
        }
        _cfg.ActivePreset = "";
        _svc.ResetCurveState(id);
        _save();
        _svc.Kick();
        RefreshFromLatest(true);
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
        _svc.CancelSceneOverride();
        var cc = _svc.GetConfig(id);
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
        _svc.CancelSceneOverride();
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
        _svc.CancelSceneOverride();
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
        foreach (var kv in ui.SrcButtons) SetChipActive(kv.Value, kv.Key == cc.TempSource);
        ui.TxtCurveLive.Text = t.HasValue
            ? $"当前 {TempSources.Label(cc.TempSource)} {t.Value:0}°C → 目标占空比 {pwm:0}%（实时生效）"
            : "等待温度数据…拖动圆点：横轴 30–95°C，纵轴 0–100%";
    }

    // ---------- 面板高度拖拽 ----------

    private void ApplyManualHeight(double h)
    {
        var wa = SystemParameters.WorkArea;
        double minH = 300, maxH = Math.Max(minH, wa.Height - 16);
        SizeToContent = SizeToContent.Manual;
        MaxHeight = maxH;
        Height = Math.Clamp(h, minH, maxH);
        ScrollFans.MaxHeight = double.PositiveInfinity;
    }

    private void ResetAutoHeight()
    {
        _cfg.WindowHeight = 0;
        _save();
        SizeToContent = SizeToContent.Height;
        try { MaxHeight = Math.Max(480, SystemParameters.WorkArea.Height - 24); } catch { }
        ScrollFans.MaxHeight = 560;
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
        var wa = SystemParameters.WorkArea;
        double minH = 300, maxH = Math.Max(minH, _resizeBottom - (wa.Top + 8));
        double h = Math.Clamp(_resizeStartHeight - dy, minH, maxH); // 向上拖（dy<0）→ 变高，底边保持贴住任务栏
        if (SizeToContent != SizeToContent.Manual) SizeToContent = SizeToContent.Manual;
        ScrollFans.MaxHeight = double.PositiveInfinity;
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
        PositionNearTray();
    }
}