using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Threading;

namespace HubSMX;

/// <summary>
/// 任务栏内部信息条：无边框置顶窗口，按任务栏/托盘/图标的实时几何自动摆进任务栏空白段
/// （左邻任务栏图标、右邻托盘区），显示 CPU/GPU 温度、CPU 风扇转速占空比、
/// 当前控温曲线缩略图与实时工作点。悬停展开主面板，点击打开主面板；前台全屏或没有足够空间时自动隐藏。
/// 用 WinForms + GDI+ 自绘（Win11 上跨进程 WS_CHILD 子窗口无法被 DWM 合成，改贴任务栏带内实现同样观感）。
/// </summary>
public sealed class TaskbarStrip : Form
{
    /// <summary>完整模式（带曲线缩略图）的目标宽度（DIP）。</summary>
    public const double DesiredFullWidth = 432;
    /// <summary>紧凑模式（隐藏曲线缩略图，只留温度+转速）的目标宽度（DIP）。</summary>
    public const double CompactWidth = 320;

    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint WS_EX_APPWINDOW = 0x00040000;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const int SW_HIDE = 0;

    private static readonly HashSet<string> SystemTaskbarClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Start", "ReBarWindow32", "MSTaskSwWClass", "MSTaskListWClass", "TrayNotifyWnd",
        "TrayClockWClass", "TrayShowDesktopButtonWClass", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "TrayInputIndicatorWClass", "TrayThumbnailWindow", "TrayIcon", "Windows.UI.Core.CoreWindow"
    };

    private static readonly StringFormat Sf = new(StringFormat.GenericTypographic)
    {
        FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip
    };

    private readonly AppConfig _cfg;
    private readonly Action _onHover;
    private readonly Action _onClick;
    private readonly bool _forceOff;
    private readonly DispatcherTimer _timer;
    private IntPtr _hwnd;
    private bool _created;
    private bool _shown;
    private int _mode;          // 0=隐藏 1=紧凑 2=完整
    private int _lastIconRight = -1;
    private int _lastX, _lastY, _lastW, _lastH;

    // 绘制数据
    private string _cpuText = "--", _gpuText = "--", _fanText = "-- RPM · --", _tagText = "";
    private Color _cpuColor = Color.FromArgb(242, 246, 252);
    private Color _gpuColor = Color.FromArgb(242, 246, 252);
    private bool _tagVisible;
    private Color _tagBg = Color.FromArgb(0x33, 0xD6, 0x5C, 0x5C);
    private Color _tagFg = Color.FromArgb(0xFF, 0xD2, 0xD2);
    private IReadOnlyList<CurvePoint> _pts = Array.Empty<CurvePoint>();
    private double? _temp, _pct;
    private Color _accent = Color.FromArgb(87, 169, 255);
    private bool _active = true;
    private string _thumbLabel = "CPU 曲线";
    private Color _taskbarBg = Color.FromArgb(0x20, 0x20, 0x20);

    public bool IsDocked => !_forceOff && _cfg.ShowTaskbarStrip && _shown;

    /// <summary>Explorer 重启导致子窗口被销毁时，请求 SmxApp 重建一个信息条。</summary>
    public Action RecreateRequested { get; set; }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= unchecked((int)(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
            cp.ExStyle &= ~unchecked((int)WS_EX_APPWINDOW);
            return cp;
        }
    }

    public TaskbarStrip(AppConfig cfg, Action onHover, Action onClick, bool forceOff = false)
    {
        _cfg = cfg;
        _onHover = onHover;
        _onClick = onClick;
        _forceOff = forceOff;

        Text = "HubSMX 任务栏信息条";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-4000, -4000);
        Size = new Size(864, 72);
        AutoScaleMode = AutoScaleMode.None;
        MinimizeBox = false;
        MaximizeBox = false;
        ControlBox = false;
        BackColor = Color.FromArgb(0x16, 0x1D, 0x27);
        DoubleBuffered = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);
        Cursor = Cursors.Hand;

        MouseEnter += (_, __) => { try { _onHover?.Invoke(); } catch { } };
        MouseUp += (_, e) => { if (e.Button == MouseButtons.Left) { try { _onClick?.Invoke(); } catch { } } };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        _timer.Tick += (_, __) => TimerTick();
        _timer.Start();
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // 全部在 OnPaint 里自绘，避免闪烁
    }

    // ---------- 生命周期 ----------

    private void TimerTick()
    {
        if (_forceOff) { HideRaw(); return; }
        try
        {
            if (_created && (_hwnd == IntPtr.Zero || !IsWindow(_hwnd)))
            {
                _timer.Stop();
                var cb = RecreateRequested;
                RecreateRequested = null;
                try { cb?.Invoke(); } catch { }
                return;
            }

            bool want = _cfg.ShowTaskbarStrip && !IsForegroundFullscreen();
            if (!want)
            {
                HideRaw();
                return;
            }
            if (!EnsureCreated())
            {
                HideRaw();
                return;
            }
            if (!LayoutAndShow()) HideRaw();
        }
        catch
        {
            HideRaw();
        }
    }

    public void ApplyVisibility()
    {
        TimerTick();
    }

    private bool EnsureCreated()
    {
        if (_created)
        {
            if (_hwnd == IntPtr.Zero) _hwnd = Handle;
            return _hwnd != IntPtr.Zero;
        }
        try
        {
            Show(); // 顶层无边框窗口，屏幕外显示后再摆到任务栏空档
            _hwnd = Handle;
            _created = _hwnd != IntPtr.Zero;
            return _created;
        }
        catch { return false; }
    }

    private void HideRaw()
    {
        _mode = 0;
        _shown = false;
        _lastW = _lastH = 0;
        try
        {
            if (_hwnd != IntPtr.Zero && IsWindow(_hwnd) && IsWindowVisible(_hwnd))
                ShowWindow(_hwnd, SW_HIDE);
        }
        catch { }
    }

    private bool LayoutAndShow()
    {
        IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero || !IsWindow(taskbar) || !IsWindowVisible(taskbar)) return false;
        if (!GetWindowRect(taskbar, out RECT tb)) return false;
        int tbW = tb.Right - tb.Left, tbH = tb.Bottom - tb.Top;
        if (tbW < 300 || tbH < 24 || tbH > 120) return false;
        if (tbW < tbH * 8) return false; // 竖向任务栏不支持

        int dpi = (int)GetDpiForWindow(_hwnd);
        if (dpi < 96) dpi = 96;
        double scale = dpi / 96.0;

        int trayLeft = tb.Right - (int)Math.Round(180 * scale);
        IntPtr tray = FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        if (tray != IntPtr.Zero && GetWindowRect(tray, out RECT tr) && tr.Left > tb.Left) trayLeft = tr.Left;

        int gapIcon = (int)Math.Round(8 * scale);
        int gapRight = (int)Math.Round(5 * scale);

        var overlays = FindOtherTaskbarOverlays(taskbar, tb);
        int rightEdge = trayLeft - gapRight;
        foreach (var o in overlays)
        {
            if (o.Left > tb.Left + 40 && o.Left < rightEdge)
                rightEdge = Math.Min(rightEdge, o.Left - gapIcon);
        }

        RECT? own = null;
        if (GetWindowRect(_hwnd, out RECT ownR) && ownR.Right > ownR.Left) own = ownR;
        var exclude = new List<RECT>();
        if (own.HasValue) exclude.Add(own.Value);
        exclude.AddRange(overlays);
        int iconRight = ScanLastOccupiedX(tb, trayLeft, exclude);
        if (iconRight >= 0) _lastIconRight = iconRight;
        else if (_lastIconRight >= 0) iconRight = _lastIconRight;

        int leftBoundary = tb.Left + (int)Math.Round(44 * scale);
        if (iconRight > 0) leftBoundary = Math.Max(leftBoundary, iconRight + gapIcon);
        int avail = rightEdge - leftBoundary;
        if (avail <= 0) return false;

        int fullPx = (int)Math.Round(DesiredFullWidth * scale);
        int compactPx = (int)Math.Round(CompactWidth * scale);
        int mode;
        if (_mode == 2)
        {
            if (avail >= fullPx - 4) mode = 2;
            else if (avail >= compactPx - 4) mode = 1;
            else mode = 0;
        }
        else if (_mode == 1)
        {
            if (avail >= fullPx + 8) mode = 2;
            else if (avail >= compactPx - 4) mode = 1;
            else mode = 0;
        }
        else
        {
            if (avail >= fullPx + 4) mode = 2;
            else if (avail >= compactPx + 2) mode = 1;
            else mode = 0;
        }
        if (mode == 0) return false;

        int widthPx = mode == 2 ? fullPx : compactPx;
        if (widthPx > avail) widthPx = avail;
        int xScreen = rightEdge - widthPx;

        int cardH = tbH - (int)Math.Round(4 * scale); // 上下各缩 2 DIP，让胶囊嵌在任务栏带内部
        if (cardH < 20) cardH = tbH;
        int yScreen = tb.Top + (tbH - cardH) / 2;

        // 顶层置顶分层窗口贴在任务栏空档内（视觉上等同于嵌在任务栏里，避免跨进程子窗口在 Win11 上不合成的问题）
        if (_lastX != xScreen || _lastY != yScreen || _lastW != widthPx || _lastH != cardH || !IsWindowVisible(_hwnd))
        {
            SetWindowPos(_hwnd, new IntPtr(-1), xScreen, yScreen, widthPx, cardH, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            _lastX = xScreen; _lastY = yScreen; _lastW = widthPx; _lastH = cardH;
            Invalidate();
        }

        bool modeChanged = _mode != mode;
        _mode = mode;
        _shown = true;
        if (modeChanged) Invalidate();
        return true;
    }

    private List<RECT> FindOtherTaskbarOverlays(IntPtr taskbar, RECT tb)
    {
        var list = new List<RECT>();
        try
        {
            EnumChildWindows(taskbar, (h, l) =>
            {
                try
                {
                    if (h == _hwnd || !IsWindowVisible(h)) return true;
                    GetWindowThreadProcessId(h, out uint pid);
                    if (pid == (uint)Environment.ProcessId) return true;
                    var cls = new System.Text.StringBuilder(64);
                    GetClassName(h, cls, cls.Capacity);
                    string c = cls.ToString();
                    if (SystemTaskbarClasses.Contains(c)) return true;
                    if (!GetWindowRect(h, out RECT r)) return true;
                    int w = r.Right - r.Left, hgt = r.Bottom - r.Top;
                    if (w < 50 || hgt < 16 || hgt > (tb.Bottom - tb.Top) + 4) return true;
                    if (r.Top < tb.Top - 4 || r.Bottom > tb.Bottom + 4) return true;
                    if (r.Left <= tb.Left + 40 || r.Right > tb.Right) return true;
                    list.Add(r);
                }
                catch { }
                return true;
            }, IntPtr.Zero);
        }
        catch { }
        return list;
    }

    /// <summary>扫描任务栏带，返回最右侧有图标/亮色内容的屏幕 X；没有则返回 -1。</summary>
    private int ScanLastOccupiedX(RECT tb, int trayLeft, List<RECT> exclude)
    {
        try
        {
            int width = Math.Min(trayLeft, tb.Right) - tb.Left;
            int height = tb.Bottom - tb.Top;
            if (width < 64 || height < 16) return -1;

            using var bmp = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(tb.Left, tb.Top, 0, 0, new Size(width, height));
            }
            var data = bmp.LockBits(new Rectangle(0, 0, width, height),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                int stride = data.Stride;
                byte[] buf = new byte[stride * height];
                Marshal.Copy(data.Scan0, buf, 0, buf.Length);

                var samples = new List<int>(width / 4 * height / 4 + 16);
                var buckets = new Dictionary<int, int[]>();
                for (int x = 0; x < width; x += 4)
                {
                    for (int y = 6; y < height - 6; y += 4)
                    {
                        int i = y * stride + x * 4;
                        int b = buf[i], g2 = buf[i + 1], r2 = buf[i + 2];
                        int lum = (b * 29 + g2 * 150 + r2 * 77) >> 8;
                        samples.Add(lum);
                        int q = ((r2 >> 4) << 8) | ((g2 >> 4) << 4) | (b >> 4);
                        if (!buckets.TryGetValue(q, out var acc)) { acc = new int[4]; buckets[q] = acc; }
                        acc[0]++; acc[1] += r2; acc[2] += g2; acc[3] += b;
                    }
                }
                if (samples.Count == 0) return -1;
                samples.Sort();
                int median = samples[samples.Count / 2];
                int threshold = median + 30;
                if (buckets.Count > 0)
                {
                    var top = buckets.Values.OrderByDescending(a => a[0]).First();
                    if (top[0] > 0)
                        _taskbarBg = Color.FromArgb(top[1] / top[0], top[2] / top[0], top[3] / top[0]);
                }

                int last = -1;
                for (int x = 0; x < width; x++)
                {
                    int screenX = tb.Left + x;
                    bool skipped = false;
                    foreach (var ex in exclude)
                    {
                        if (screenX >= ex.Left - 2 && screenX <= ex.Right + 2) { skipped = true; break; }
                    }
                    if (skipped) continue;
                    int mx = 0;
                    for (int y = 4; y < height - 4; y += 2)
                    {
                        int i = y * stride + x * 4;
                        int lum = (buf[i] * 29 + buf[i + 1] * 150 + buf[i + 2] * 77) >> 8;
                        if (lum > mx) mx = lum;
                    }
                    if (mx > threshold) last = x;
                }
                return last >= 0 ? tb.Left + last : -1;
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }
        catch { return -1; }
    }

    public bool IsCursorOver()
    {
        try
        {
            if (_hwnd == IntPtr.Zero || !IsWindowVisible(_hwnd)) return false;
            return TrayArea.IsCursorOverWindow(_hwnd);
        }
        catch { return false; }
    }

    // ---------- 数据更新 ----------

    private static Color Hex(string hex) => ColorTranslator.FromHtml(hex);

    private static Color TempColor(double? t)
    {
        if (t.HasValue && t.Value >= 85) return Hex("#FF6B6B");
        if (t.HasValue && t.Value >= 70) return Hex("#FFA94D");
        return Hex("#F2F6FC");
    }

    public void Update(SensorSnapshot s, FanService svc)
    {
        if (s == null) return;
        try
        {
            bool changed = false;
            string cpu = s.CpuTemp.HasValue ? $"{s.CpuTemp.Value:0}°" : "--";
            Color cpuColor = TempColor(s.CpuTemp);
            if (cpu != _cpuText) { _cpuText = cpu; changed = true; }
            if (cpuColor != _cpuColor) { _cpuColor = cpuColor; changed = true; }
            string gpuTxt = s.GpuTemp.HasValue ? $"{s.GpuTemp.Value:0}°" : "--";
            Color gpuColor = TempColor(s.GpuTemp);
            if (gpuTxt != _gpuText) { _gpuText = gpuTxt; changed = true; }
            if (gpuColor != _gpuColor) { _gpuColor = gpuColor; changed = true; }

            bool tagVis = false;
            string tag = "";
            Color tagBg = Hex("#33D65C5C"), tagFg = Hex("#FFD2D2");
            if (s.AlarmActive)
            {
                tag = "高温保护"; tagVis = true;
                tagBg = Hex("#33D65C5C"); tagFg = Hex("#FFD2D2");
            }
            else if (s.BoostActive && s.BoostRemainingSec > 0)
            {
                int m = s.BoostRemainingSec / 60, sec = s.BoostRemainingSec % 60;
                tag = $"全速 {m}:{sec:00}"; tagVis = true;
                tagBg = Hex("#33F0A23C"); tagFg = Hex("#FFD9A6");
            }
            else if (s.SceneActive)
            {
                tag = "性能场景"; tagVis = true;
                tagBg = Hex("#3357A9FF"); tagFg = Hex("#BBDCFF");
            }
            if (tagVis != _tagVisible || tag != _tagText) { _tagVisible = tagVis; _tagText = tag; changed = true; }
            if (tagBg != _tagBg) { _tagBg = tagBg; changed = true; }
            if (tagFg != _tagFg) { _tagFg = tagFg; changed = true; }

            var cpuFan = s.Channels.FirstOrDefault(c => c.Kind == "cpu" && c.HasFan) ?? s.Channels.FirstOrDefault(c => c.Kind == "cpu");
            string fan;
            if (cpuFan != null)
            {
                string rpm = cpuFan.Rpm.HasValue ? $"{cpuFan.Rpm.Value:0}" : "--";
                if (_tagVisible) fan = $"{rpm} RPM";
                else
                {
                    string pwm = cpuFan.Pwm.HasValue ? $"{cpuFan.Pwm.Value:0}%" : "--";
                    fan = $"{rpm} RPM · {pwm}";
                }
            }
            else fan = "-- RPM · --";
            if (fan != _fanText) { _fanText = fan; changed = true; }

            if (_mode == 2)
            {
                var gpu = s.Channels.FirstOrDefault(c => c.Kind == "gpu");
                ChannelView pick = null;
                bool active = false;
                if (cpuFan != null && cpuFan.Mode == FanMode.Curve) { pick = cpuFan; active = true; }
                else if (gpu != null && gpu.Mode == FanMode.Curve) { pick = gpu; active = true; }
                else pick = cpuFan ?? gpu;

                if (pick != null && svc != null)
                {
                    var cc = svc.GetConfig(pick.Id);
                    var pts = cc.Points != null && cc.Points.Count >= 2 ? cc.Points : CurvePresets.Get("balanced");
                    bool isGpu = pick.Kind == "gpu";
                    double? temp = cc.TempSource != null && s.TempsByKey.TryGetValue(cc.TempSource, out var tv) && tv.HasValue
                        ? tv
                        : (isGpu ? s.GpuTemp : s.CpuTemp);
                    double? pct = temp.HasValue ? Math.Clamp(Math.Round(CurveMath.Eval(pts, temp.Value)), 0, 100) : (double?)null;
                    Color accent = isGpu ? Hex("#3DDC97") : Hex("#57A9FF");
                    string label = isGpu ? "GPU 曲线" : "CPU 曲线";
                    _pts = pts;
                    _temp = temp;
                    _pct = pct;
                    _accent = accent;
                    _active = active;
                    _thumbLabel = label;
                }
                changed = true;
            }

            if (changed && _shown)
            {
                try { Invalidate(); } catch { }
            }
        }
        catch { }
    }

    // ---------- GDI+ 绘制 ----------

    private static Font MakeFont(string family, float pixelSize, FontStyle style = FontStyle.Regular)
        => new Font(family, pixelSize, style, GraphicsUnit.Pixel);

    private float DrawText(Graphics g, string text, Font font, Color color, float x, float h, StringFormat sf = null)
    {
        sf ??= Sf;
        var m = g.MeasureString(text, font, new PointF(0, 0), sf);
        using var br = new SolidBrush(color);
        float y = (h - m.Height) / 2f;
        g.DrawString(text, font, br, x, y, sf);
        return m.Width;
    }

    private static float Measure(Graphics g, string text, Font font, StringFormat sf = null)
        => g.MeasureString(text, font, new PointF(0, 0), sf ?? Sf).Width;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        if (_hwnd == IntPtr.Zero) _hwnd = Handle;
        int dpi = 96;
        try { dpi = (int)GetDpiForWindow(_hwnd); } catch { }
        if (dpi < 96) dpi = 96;
        float s = dpi / 96f;
        float w = ClientSize.Width, h = ClientSize.Height;
        if (w < 20 || h < 12) return;

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(_taskbarBg); // 圆角外填任务栏背景色，边缘抗锯齿自然过渡

        // 卡片底与边框
        float radius = 8 * s;
        using (var path = RoundRect(new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), radius))
        {
            using var bg = new SolidBrush(Hex("#161D27"));
            g.FillPath(bg, path);
            using var pen = new Pen(Hex("#334A66"), Math.Max(1f, s));
            g.DrawPath(pen, path);
        }

        float x = 10 * s;
        using var fTempLabel = MakeFont("Segoe UI", 11 * s, FontStyle.Bold);
        using var fTempVal = MakeFont("Segoe UI", 15.5f * s, FontStyle.Bold);
        using var fFanLabel = MakeFont("Microsoft YaHei UI", 10.5f * s, FontStyle.Bold);
        using var fFanVal = MakeFont("Segoe UI", 12.5f * s, FontStyle.Bold);
        using var fTag = MakeFont("Microsoft YaHei UI", 9 * s, FontStyle.Bold);

        // CPU
        x += DrawText(g, "CPU", fTempLabel, Hex("#57A9FF"), x, h) + 4 * s;
        x += DrawText(g, _cpuText, fTempVal, _cpuColor, x, h);
        DrawSep(g, ref x, h, s);

        // GPU
        x += DrawText(g, "GPU", fTempLabel, Hex("#3DDC97"), x, h) + 4 * s;
        x += DrawText(g, _gpuText, fTempVal, _gpuColor, x, h);
        DrawSep(g, ref x, h, s);

        // 右侧曲线缩略图区域
        RectangleF thumbRect = RectangleF.Empty;
        float rightLimit = w - 8 * s;
        if (_mode == 2)
        {
            float tw = 108 * s, th = 28 * s;
            thumbRect = new RectangleF(rightLimit - tw, (h - th) / 2f, tw, th);
            rightLimit = thumbRect.X - 7 * s;
        }

        // 风扇区
        x += DrawText(g, "CPU扇", fFanLabel, Hex("#8AA4C4"), x, h) + 5 * s;
        float tagW = 0, tagH = 16 * s;
        if (_tagVisible && !string.IsNullOrEmpty(_tagText))
        {
            tagW = Measure(g, _tagText, fTag) + 10 * s;
            if (tagW > rightLimit - x - 4 * s) tagW = Math.Max(0, rightLimit - x - 4 * s);
        }
        float valAvail = rightLimit - x - (tagW > 0 ? tagW + 6 * s : 0);
        if (valAvail > 4 * s)
        {
            var state = g.Save();
            g.SetClip(new RectangleF(x, 0, valAvail, h), CombineMode.Intersect);
            DrawText(g, _fanText, fFanVal, Hex("#EAF1FB"), x, h);
            g.Restore(state);
        }
        if (tagW > 0)
        {
            float tx = rightLimit - tagW;
            var tr = new RectangleF(tx, (h - tagH) / 2f, tagW, tagH);
            using var tp = RoundRect(tr, 5 * s);
            using var tb = new SolidBrush(_tagBg);
            g.FillPath(tb, tp);
            var m = g.MeasureString(_tagText, fTag, new PointF(0, 0), Sf);
            using var fg = new SolidBrush(_tagFg);
            g.DrawString(_tagText, fTag, fg, tx + (tagW - m.Width) / 2f, (h - m.Height) / 2f, Sf);
        }

        if (_mode == 2 && thumbRect.Width > 4)
            DrawCurveThumb(g, thumbRect, s);
    }

    private void DrawSep(Graphics g, ref float x, float h, float s)
    {
        x += 7 * s;
        using var pen = new Pen(Hex("#263A52"), Math.Max(1f, s * 0.8f));
        g.DrawLine(pen, x, (h - 16 * s) / 2f, x, (h + 16 * s) / 2f);
        x += 1 + 7 * s;
    }

    private void DrawCurveThumb(Graphics g, RectangleF r, float s)
    {
        using (var path = RoundRect(new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f), 5 * s))
        {
            using var bg = new SolidBrush(Hex("#0B1018"));
            g.FillPath(bg, path);
            using var pen = new Pen(Color.FromArgb(78, 86, 118, 158), Math.Max(1f, s));
            g.DrawPath(pen, path);
        }

        using (var fLabel = MakeFont("Microsoft YaHei UI", 8.2f * s, FontStyle.Bold))
        {
            var c = _active ? Color.FromArgb(210, 150, 176, 210) : Color.FromArgb(140, 150, 176, 210);
            using var br = new SolidBrush(c);
            g.DrawString(_thumbLabel, fLabel, br, r.X + 5 * s, r.Y + 1.5f * s, Sf);
        }

        if (_pts == null || _pts.Count < 2) return;
        float padL = 5 * s, padR = 5 * s, top = 13 * s, bottom = r.Height - 3 * s;
        float MapX(double t) => r.X + padL + (float)Math.Clamp((t - 30.0) / 65.0, 0, 1) * (r.Width - padL - padR);
        float MapY(double p) => r.Y + bottom - (float)Math.Clamp(p / 100.0, 0, 1) * (bottom - top);

        var ordered = _pts.OrderBy(p => p.T).ToList();
        var fillPts = new List<PointF>();
        fillPts.Add(new PointF(MapX(ordered[0].T), r.Y + bottom));
        fillPts.Add(new PointF(MapX(ordered[0].T), MapY(ordered[0].P)));
        for (int i = 1; i < ordered.Count; i++) fillPts.Add(new PointF(MapX(ordered[i].T), MapY(ordered[i].P)));
        fillPts.Add(new PointF(MapX(ordered[ordered.Count - 1].T), r.Y + bottom));
        int a1 = _active ? 86 : 40, a2 = _active ? 6 : 2;
        using (var fill = new LinearGradientBrush(new PointF(0, r.Y + top), new PointF(0, r.Y + bottom),
                   Color.FromArgb(a1, _accent), Color.FromArgb(a2, _accent)))
        {
            g.FillPolygon(fill, fillPts.ToArray());
        }

        var linePts = new List<PointF>();
        for (int i = 0; i < ordered.Count; i++) linePts.Add(new PointF(MapX(ordered[i].T), MapY(ordered[i].P)));
        int sa = _active ? 255 : 130;
        using (var pen = new Pen(Color.FromArgb(sa, _accent), Math.Max(1.2f, 1.5f * s)))
        {
            pen.LineJoin = LineJoin.Round;
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            g.DrawLines(pen, linePts.ToArray());
        }

        if (_active && _temp.HasValue)
        {
            float tx = MapX(_temp.Value);
            using (var guide = new Pen(Color.FromArgb(110, 255, 180, 84), Math.Max(1f, s * 0.8f)))
            {
                guide.DashStyle = DashStyle.Dot;
                g.DrawLine(guide, tx, r.Y + top, tx, r.Y + bottom);
            }
            if (_pct.HasValue)
            {
                float ty = MapY(_pct.Value);
                float dr = 2.6f * s;
                using var dot = new SolidBrush(Color.FromArgb(255, 180, 84));
                using var dp = new Pen(Color.FromArgb(30, 20, 8), Math.Max(1f, s));
                g.FillEllipse(dot, tx - dr, ty - dr, dr * 2, dr * 2);
                g.DrawEllipse(dp, tx - dr, ty - dr, dr * 2, dr * 2);
            }
        }
    }

    private static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0.5f) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // ---------- Win32 ----------
    private delegate bool EnumWindowsProc(IntPtr h, IntPtr l);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string cls, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string name);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr h, ref POINT pt);
    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr h);
    [DllImport("user32.dll")]
    private static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr h, int idx);
    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr h, int idx, int val);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc cb, IntPtr l);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);
    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr h, System.Text.StringBuilder sb, int n);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMon, ref MONITORINFO mi);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }

    private bool IsForegroundFullscreen()
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == _hwnd) return false;
            GetWindowThreadProcessId(fg, out uint pid);
            if (pid == (uint)Environment.ProcessId) return false;
            var cls = new System.Text.StringBuilder(64);
            GetClassName(fg, cls, cls.Capacity);
            string c = cls.ToString();
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd" || c == "MultitaskingViewFrame") return false;
            if (!GetWindowRect(fg, out var r)) return false;
            // 以“覆盖整块显示器（含任务栏带）”判断全屏；普通最大化窗口只到工作区底边，不会误判
            IntPtr mon = MonitorFromWindow(fg, 2); // MONITOR_DEFAULTTONEAREST
            RECT mr;
            if (mon != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                if (GetMonitorInfo(mon, ref mi)) mr = mi.rcMonitor;
                else mr = new RECT { Left = 0, Top = 0, Right = GetSystemMetrics(0), Bottom = GetSystemMetrics(1) };
            }
            else mr = new RECT { Left = 0, Top = 0, Right = GetSystemMetrics(0), Bottom = GetSystemMetrics(1) };
            bool covers = r.Left <= mr.Left + 1 && r.Top <= mr.Top + 1 && r.Right >= mr.Right - 1 && r.Bottom >= mr.Bottom - 1;
            return covers && !IsZoomed(fg);
        }
        catch { return false; }
    }

    public void CloseForExit()
    {
        try
        {
            _timer.Stop();
            if (_hwnd != IntPtr.Zero && IsWindow(_hwnd)) ShowWindow(_hwnd, SW_HIDE);
        }
        catch { }
        try { Close(); } catch { }
        try { Dispose(); } catch { }
    }
}