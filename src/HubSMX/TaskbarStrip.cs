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
/// （左邻任务栏图标、右邻托盘区），两行排版显示 CPU / GPU 温度、功率、利用率与电压、网速上下行、磁盘读写速率、
/// 物理内存与已提交内存，以及 CPU+GPU 总功率走势缩略图。悬停展开主面板，点击打开主面板；前台全屏或没有足够空间时自动隐藏。
/// 用 WinForms + GDI+ 自绘的顶层置顶分层窗口（颜色键挖空任务栏背景色，只显示圆角卡片）；
/// 不挂进 Shell_TrayWnd 做子窗口，避免 Win11 任务栏悬停动画出现图标残影和叠字。
/// </summary>
public sealed class TaskbarStrip : Form
{
    /// <summary>完整模式（带总功率走势缩略图）的固定宽度（DIP）。</summary>
    public const double DesiredFullWidth = 508;
    /// <summary>紧凑模式隐藏走势缩略图，只保留数值列，左右按内容紧凑收拢。</summary>
    public const double CompactWidth = 420;

    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint WS_EX_APPWINDOW = 0x00040000;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint LWA_COLORKEY = 0x00000001;
    private const int GWL_STYLE = -16;
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const int SW_HIDE = 0;
    private const int WM_LBUTTONDOWN = 0x0201;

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
    private uint _colorKey;
    private bool _hasColorKey;

    // 绘制数据（两行：上排 CPU，下排 GPU，后面依次是利用率/电压、内存、读写、网速）
    private string _cpuTempText = "--", _cpuPowerText = "--W", _upText = "0B", _downText = "0B", _todayUpText = "--", _todayDownText = "--", _readText = "0B", _writeText = "0B", _tagText = "";
    private string _gpuTempText = "--", _gpuPowerText = "--W", _totalPowerText = "--W";
    private string _memPhysText = "--/--G", _memCommitText = "--/--G";
    private string _cpuAvText = "--% --V", _gpuAvText = "--% --V";
    private string _heartText = "--";
    private Color _cpuColor = Color.FromArgb(242, 246, 252);
    private Color _gpuColor = Color.FromArgb(242, 246, 252);
    private Color _netColor = Color.FromArgb(234, 241, 251);
    private readonly Dictionary<string, string> _extraText = new();
    private readonly Dictionary<string, Color> _extraColor = new();
    private string _widthSig = "";
    private double _cachedFullDip = DesiredFullWidth, _cachedCompactDip = CompactWidth;

    private sealed class ExtraDef
    {
        public string Key, Label, Sample;
        public ExtraDef(string key, string label, string sample) { Key = key; Label = label; Sample = sample; }
    }

    private static readonly ExtraDef[] ExtraDefs =
    {
        new("mb_temp", "主板", "100℃"),
        new("cpu_socket_temp", "CPU座", "100℃"),
        new("vrm_temp", "VRM", "100℃"),
        new("pch_temp", "PCH", "100℃"),
        new("mem_temp", "内存", "100℃"),
        new("ssd_temp", "SSD", "100℃"),
        new("vram", "显存", "99.9/99.9G"),
    };
    private double[] _powerTrend = Array.Empty<double>();
    private double? _lastPower;
    private DateTime _lastClickAt = DateTime.MinValue;
    private bool _tagVisible;
    private Color _tagBg = Color.FromArgb(0x33, 0xD6, 0x5C, 0x5C);
    private Color _tagFg = Color.FromArgb(0xFF, 0xD2, 0xD2);
    private Color _taskbarBg = Color.FromArgb(0x20, 0x20, 0x20);

    // 任务栏扫描复用缓冲，避免每秒重建整条任务栏位图/字节数组造成 GC 堆膨胀
    private Bitmap _scanBmp;
    private Graphics _scanG;
    private byte[] _scanBuf;
    private int[] _scanSamples;
    private int _scanW, _scanH;
    private readonly int[] _bucketCount = new int[4096];
    private readonly int[] _bucketR = new int[4096];
    private readonly int[] _bucketG = new int[4096];
    private readonly int[] _bucketB = new int[4096];

    public bool IsDocked => !_forceOff && _cfg.ShowTaskbarStrip && _shown;

    /// <summary>Explorer 重启导致子窗口被销毁时，请求 SmxApp 重建一个信息条。</summary>
    public Action RecreateRequested { get; set; }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= unchecked((int)(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED));
            cp.ExStyle &= ~unchecked((int)WS_EX_APPWINDOW);
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_LBUTTONDOWN)
        {
            try { _onClick?.Invoke(); } catch { }
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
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
        BackColor = Color.FromArgb(0x20, 0x20, 0x20);
        DoubleBuffered = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.StandardClick, true);

        MouseEnter += (_, __) => { try { if (!IsForegroundFullscreen()) _onHover?.Invoke(); } catch { } };
        // 默认单击任务栏信息条打开主面板，悬停仍展开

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
            _hwnd = Handle; // 创建顶层隐藏句柄，由 LayoutAndShow 以 HWND_TOPMOST 覆盖到任务栏空白段
            _created = _hwnd != IntPtr.Zero;
            if (_created) ApplyColorKey();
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

        int fullPx = (int)Math.Round(ComputeDesiredWidths().full * scale);
        int compactPx = (int)Math.Round(ComputeDesiredWidths().compact * scale);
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
        // 用户额外开启了很多参数导致内容宽度超过任务栏空位时，不整体隐藏：保留左侧核心数值，右侧超出部分裁剪
        if (mode == 0 && avail >= (int)Math.Round(380 * scale))
        {
            mode = 1;
        }
        if (mode == 0) return false;

        int widthPx = mode == 2 ? fullPx : compactPx;
        if (widthPx > avail) widthPx = avail;
        int xScreen = rightEdge - widthPx;

        int cardH = tbH - (int)Math.Round(4 * scale); // 上下各缩 2 DIP，让胶囊嵌在任务栏带内部
        if (cardH < 20) cardH = tbH;
        int yScreen = tb.Top + (tbH - cardH) / 2;

        // 不使用 SetParent 挂进 Shell_TrayWnd：分层子窗口会在 Win11 任务栏悬停动画时破坏合成，
        // 导致任务栏图标残影、旧图标和提示文字叠在一块。改为顶层置顶的透明色键窗口，只覆盖任务栏空白段。
        if (GetParent(_hwnd) != IntPtr.Zero)
        {
            ShowWindow(_hwnd, SW_HIDE);
            SetParent(_hwnd, IntPtr.Zero);
            int style0 = GetWindowLong(_hwnd, GWL_STYLE);
            style0 &= ~WS_CHILD;
            style0 |= WS_POPUP | WS_VISIBLE | WS_CLIPSIBLINGS;
            SetWindowLong(_hwnd, GWL_STYLE, style0);
            _lastX = _lastY = _lastW = _lastH = 0;
        }
        ApplyColorKey();

        if (_lastX != xScreen || _lastY != yScreen || _lastW != widthPx || _lastH != cardH || !IsWindowVisible(_hwnd))
        {
            SetWindowPos(_hwnd, HWND_TOPMOST, xScreen, yScreen, widthPx, cardH, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            _lastX = xScreen; _lastY = yScreen; _lastW = widthPx; _lastH = cardH;
            Invalidate();
        }
        else
        {
            // 资源管理器重启或任务栏重新置顶后，保持信息条仍在任务栏上方
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        bool modeChanged = _mode != mode;
        _mode = mode;
        _shown = true;
        if (modeChanged) Invalidate();
        return true;
    }

    private void ApplyChildWindowStyle()
    {
        int style = GetWindowLong(_hwnd, GWL_STYLE);
        style &= ~WS_POPUP;
        style |= WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS;
        SetWindowLong(_hwnd, GWL_STYLE, style);
    }

    private void ApplyColorKey()
    {
        if (_hwnd == IntPtr.Zero) return;
        uint key = (uint)(_taskbarBg.R | (_taskbarBg.G << 8) | (_taskbarBg.B << 16));
        if (_hasColorKey && key == _colorKey) return;
        _colorKey = key;
        _hasColorKey = true;
        SetLayeredWindowAttributes(_hwnd, key, 0, LWA_COLORKEY);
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

            if (_scanBmp == null || _scanW != width || _scanH != height)
            {
                _scanG?.Dispose();
                _scanBmp?.Dispose();
                _scanBmp = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                _scanG = Graphics.FromImage(_scanBmp);
                _scanW = width; _scanH = height;
                _scanBuf = null;
                _scanSamples = null;
            }
            _scanG.CopyFromScreen(tb.Left, tb.Top, 0, 0, new Size(width, height));

            var data = _scanBmp.LockBits(new Rectangle(0, 0, width, height),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                int stride = data.Stride;
                int bufLen = stride * height;
                if (_scanBuf == null || _scanBuf.Length != bufLen) _scanBuf = new byte[bufLen];
                Marshal.Copy(data.Scan0, _scanBuf, 0, bufLen);

                int sampleCap = ((width + 3) / 4 + 1) * (((height + 3) / 4) + 2);
                if (_scanSamples == null || _scanSamples.Length < sampleCap) _scanSamples = new int[sampleCap];
                Array.Clear(_bucketCount, 0, _bucketCount.Length);
                int sampleCount = 0;
                int maxBucket = -1;
                for (int x = 0; x < width; x += 4)
                {
                    for (int y = 6; y < height - 6; y += 4)
                    {
                        int i = y * stride + x * 4;
                        int b = _scanBuf[i], g2 = _scanBuf[i + 1], r2 = _scanBuf[i + 2];
                        int lum = (b * 29 + g2 * 150 + r2 * 77) >> 8;
                        _scanSamples[sampleCount++] = lum;
                        int q = ((r2 >> 4) << 8) | ((g2 >> 4) << 4) | (b >> 4);
                        if (_bucketCount[q] == 0)
                        {
                            if (q > maxBucket) maxBucket = q;
                            _bucketR[q] = 0; _bucketG[q] = 0; _bucketB[q] = 0;
                        }
                        _bucketCount[q]++;
                        _bucketR[q] += r2; _bucketG[q] += g2; _bucketB[q] += b;
                    }
                }
                if (sampleCount == 0) return -1;
                Array.Sort(_scanSamples, 0, sampleCount);
                int median = _scanSamples[sampleCount / 2];
                int threshold = median + 30;
                if (maxBucket >= 0)
                {
                    int top = 0;
                    for (int q = 0; q <= maxBucket; q++)
                        if (_bucketCount[q] > _bucketCount[top]) top = q;
                    if (_bucketCount[top] > 0)
                        _taskbarBg = Color.FromArgb(
                            _bucketR[top] / _bucketCount[top],
                            _bucketG[top] / _bucketCount[top],
                            _bucketB[top] / _bucketCount[top]);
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
                        int lum = (_scanBuf[i] * 29 + _scanBuf[i + 1] * 150 + _scanBuf[i + 2] * 77) >> 8;
                        if (lum > mx) mx = lum;
                    }
                    if (mx > threshold) last = x;
                }
                return last >= 0 ? tb.Left + last : -1;
            }
            finally
            {
                _scanBmp.UnlockBits(data);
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
            string cpu = s.CpuTemp.HasValue ? $"{s.CpuTemp.Value:0}℃" : "--";
            Color cpuColor = TempColor(s.CpuTemp);
            if (cpu != _cpuTempText) { _cpuTempText = cpu; changed = true; }
            if (cpuColor != _cpuColor) { _cpuColor = cpuColor; changed = true; }

            int cpuW = s.CpuPower.HasValue ? (int)Math.Round(s.CpuPower.Value, MidpointRounding.AwayFromZero) : 0;
            int gpuW = s.GpuPower.HasValue ? (int)Math.Round(s.GpuPower.Value, MidpointRounding.AwayFromZero) : 0;
            string power = s.CpuPower.HasValue ? $"{cpuW}W" : "--W";
            if (power != _cpuPowerText) { _cpuPowerText = power; changed = true; }

            string gpu = s.GpuTemp.HasValue ? $"{s.GpuTemp.Value:0}℃" : "--";
            Color gpuColor = TempColor(s.GpuTemp);
            if (gpu != _gpuTempText) { _gpuTempText = gpu; changed = true; }
            if (gpuColor != _gpuColor) { _gpuColor = gpuColor; changed = true; }
            string gpuPower = s.GpuPower.HasValue ? $"{gpuW}W" : "--W";
            if (gpuPower != _gpuPowerText) { _gpuPowerText = gpuPower; changed = true; }

            // 总功率 = 界面上显示的 CPU 瓦数 + GPU 瓦数，避免各自四舍五入后相加对不上
            string totalPower = (s.CpuPower.HasValue || s.GpuPower.HasValue)
                ? $"{(s.CpuPower.HasValue ? cpuW : 0) + (s.GpuPower.HasValue ? gpuW : 0)}W" : "--W";
            if (totalPower != _totalPowerText) { _totalPowerText = totalPower; changed = true; }

            string cpuAv = FormatAv(s.CpuLoad, s.CpuVoltage);
            string gpuAv = FormatAv(s.GpuLoad, s.GpuVoltage);
            if (cpuAv != _cpuAvText) { _cpuAvText = cpuAv; changed = true; }
            if (gpuAv != _gpuAvText) { _gpuAvText = gpuAv; changed = true; }

            string up = RateFormat.Compact(s.NetUpBps ?? 0);
            string down = RateFormat.Compact(s.NetDownBps ?? 0);
            string read = RateFormat.Compact(s.DiskReadBps ?? 0);
            string write = RateFormat.Compact(s.DiskWriteBps ?? 0);
            if (up != _upText) { _upText = up; changed = true; }
            if (down != _downText) { _downText = down; changed = true; }
            string todayUp = s.TodayNetUpBytes.HasValue ? RateFormat.CompactBytes(s.TodayNetUpBytes.Value) : "--";
            string todayDown = s.TodayNetDownBytes.HasValue ? RateFormat.CompactBytes(s.TodayNetDownBytes.Value) : "--";
            if (todayUp != _todayUpText) { _todayUpText = todayUp; changed = true; }
            if (todayDown != _todayDownText) { _todayDownText = todayDown; changed = true; }
            if (read != _readText) { _readText = read; changed = true; }
            if (write != _writeText) { _writeText = write; changed = true; }

            string memPhys = FormatMemPair(s.MemUsedGB, s.MemTotalGB);
            string memCommit = FormatMemPair(s.MemCommitUsedGB, s.MemCommitLimitGB);
            if (memPhys != _memPhysText) { _memPhysText = memPhys; changed = true; }
            if (memCommit != _memCommitText) { _memCommitText = memCommit; changed = true; }

            string heart = s.HeartRate.HasValue ? $"{s.HeartRate.Value:0}" : "--";
            if (heart != _heartText) { _heartText = heart; changed = true; }

            // 原主面板附加参数（现在设置页开关控制，可加入任务栏）
            SetExtra("mb_temp", FormatTemp(s.MbSystemTemp), TempColor(s.MbSystemTemp), ref changed);
            SetExtra("cpu_socket_temp", FormatTemp(s.CpuSocketTemp), TempColor(s.CpuSocketTemp), ref changed);
            SetExtra("vrm_temp", FormatTemp(s.VrmTemp), TempColor(s.VrmTemp), ref changed);
            SetExtra("pch_temp", FormatTemp(s.PchTemp), TempColor(s.PchTemp), ref changed);
            SetExtra("mem_temp", FormatTemp(s.MemTemp), TempColor(s.MemTemp), ref changed);
            SetExtra("ssd_temp", FormatTemp(s.DiskMaxTemp), TempColor(s.DiskMaxTemp), ref changed);
            SetExtra("vram", FormatVram(s.GpuVramUsedMb, s.GpuVramTotalMb), Hex("#A5B4FC"), ref changed);

            bool tagVis = false;
            string tag = "";
            Color tagBg = Hex("#33D65C5C"), tagFg = Hex("#FFD2D2");
            if (s.BoostActive && s.BoostRemainingSec > 0)
            {
                int m = s.BoostRemainingSec / 60, sec = s.BoostRemainingSec % 60;
                tag = $"全速 {m}:{sec:00}"; tagVis = true;
                tagBg = Hex("#33F0A23C"); tagFg = Hex("#FFD9A6");
            }
            if (tagVis != _tagVisible || tag != _tagText) { _tagVisible = tagVis; _tagText = tag; changed = true; }
            if (tagBg != _tagBg) { _tagBg = tagBg; changed = true; }
            if (tagFg != _tagFg) { _tagFg = tagFg; changed = true; }

            var trend = CombinePowerTrend(s.CpuPowerTrend, s.GpuPowerTrend);
            bool trendChanged = trend.Length != _powerTrend.Length;
            if (!trendChanged && trend.Length > 0)
            {
                double last = trend[trend.Length - 1];
                trendChanged = double.IsNaN(_lastPower ?? double.NaN) || _lastPower != last || _powerTrend[0] != trend[0];
            }
            if (trendChanged)
            {
                _powerTrend = trend;
                _lastPower = trend.Length > 0 ? trend[trend.Length - 1] : (double?)null;
                changed = true;
            }

            if (changed && _shown)
            {
                try { Invalidate(); } catch { }
            }
        }
        catch { }
    }

    /// <summary>任务栏内存显示：36/128G（已用/总量，四舍五入到整数 GB）。</summary>
    private static string FormatMemPair(double? used, double? total)
    {
        if (!used.HasValue || !total.HasValue || total.Value <= 0) return "--/--G";
        long u = (long)Math.Round(used.Value, MidpointRounding.AwayFromZero);
        long t = (long)Math.Ceiling(total.Value - 0.001);
        return $"{u}/{t}G";
    }

    /// <summary>任务栏利用率+电压显示：37% 1.16V。</summary>
    private static string FormatAv(double? load, double? voltage)
    {
        string l = load.HasValue ? $"{Math.Clamp(load.Value, 0, 100):0}%" : "--%";
        string v = voltage.HasValue ? $"{voltage.Value:0.00}V" : "--V";
        return $"{l} {v}";
    }

    private static string FormatTemp(double? t) => t.HasValue ? $"{t.Value:0}℃" : "--℃";

    private static string FormatVram(double? usedMb, double? totalMb)
    {
        if (!usedMb.HasValue || !totalMb.HasValue || totalMb.Value <= 0) return "--/--G";
        return $"{usedMb.Value / 1024.0:0.#}/{totalMb.Value / 1024.0:0.#}G";
    }

    private void SetExtra(string key, string text, Color color, ref bool changed)
    {
        if (!_extraText.TryGetValue(key, out var old) || old != text)
        {
            _extraText[key] = text;
            changed = true;
        }
        if (!_extraColor.TryGetValue(key, out var oldC) || oldC != color)
        {
            _extraColor[key] = color;
            changed = true;
        }
    }

    private string ExtraText(string key)
    {
        if (_extraText.TryGetValue(key, out var t)) return t;
        foreach (var d in ExtraDefs) if (d.Key == key) return d.Sample == "100℃" ? "--℃" : "--/--G";
        return "--";
    }

    private Color ExtraColor(string key)
        => _extraColor.TryGetValue(key, out var c) ? c : Color.FromArgb(242, 246, 252);

    public void NotifyConfigChanged()
    {
        _widthSig = "";
        try { Invalidate(); } catch { }
        ApplyVisibility();
    }

    private List<ExtraDef> EnabledExtras()
    {
        var list = new List<ExtraDef>();
        foreach (var d in ExtraDefs) if (TaskbarItems.IsOn(_cfg, d.Key)) list.Add(d);
        return list;
    }

    /// <summary>按当前开关计算任务栏条的完整/紧凑宽度（DIP）。</summary>
    private (double full, double compact) ComputeDesiredWidths()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var d in TaskbarItems.All)
            sb.Append(d.Key).Append(TaskbarItems.IsOn(_cfg, d.Key) ? '1' : '0');
        string sig = sb.ToString();
        if (sig == _widthSig) return (_cachedFullDip, _cachedCompactDip);

        bool tpOn = TaskbarItems.IsOn(_cfg, "cpu_gpu");
        bool avOn = TaskbarItems.IsOn(_cfg, "load_volt");
        bool memOn = TaskbarItems.IsOn(_cfg, "memory");
        bool diskOn = TaskbarItems.IsOn(_cfg, "disk");
        bool netOn = TaskbarItems.IsOn(_cfg, "net");
        bool todayOn = TaskbarItems.IsOn(_cfg, "net_today");
        bool chartOn = TaskbarItems.IsOn(_cfg, "power_chart");
        bool hrOn = TaskbarItems.IsOn(_cfg, "band_hr");
        var extras = EnabledExtras();

        double content;
        using (var bmp = new Bitmap(1, 1))
        using (var g = Graphics.FromImage(bmp))
        using (var fLabel = MakeFont("Segoe UI", 10.4f, FontStyle.Bold))
        using (var fVal = MakeFont("Segoe UI", 12f, FontStyle.Bold))
        using (var fUnit = MakeFont("Segoe UI", 8.5f, FontStyle.Bold))
        using (var fDiskLabel = MakeFont("Microsoft YaHei UI", 11f, FontStyle.Bold))
        {
            float sampleTempW = Measure(g, "100℃", fVal);
            float samplePowerW = Measure(g, "999W", fVal);
            float sampleAvW = Measure(g, "100% 1.39V", fVal);
            float sampleMemW = Measure(g, "128/256G", fVal);
            float sampleRateW = Measure(g, "999.9M", fVal);
            float labelW = Math.Max(Measure(g, "C", fLabel), Measure(g, "G", fLabel));
            float colonW = Measure(g, ":", fLabel);
            float diskLabelW = Math.Max(Measure(g, "读", fDiskLabel), Measure(g, "写", fDiskLabel));
            float todayLabelW = Math.Max(Measure(g, "今日↑", fDiskLabel), Measure(g, "今日↓", fDiskLabel));
            float arrowW = Math.Max(Measure(g, "↑", fLabel), Measure(g, "↓", fLabel));
            float heartLabelW = Measure(g, "♥ 心率", fLabel);
            float sampleHrW = Math.Max(heartLabelW, Measure(g, "188", fVal) + 2 + Measure(g, "BPM", fUnit));

            float x = 6f;
            bool first = true;
            if (tpOn) { x += labelW + 1 + colonW + 2 + sampleTempW + 2 + samplePowerW; first = false; }
            if (avOn) { if (!first) x += tpOn ? 2 : 8; x += sampleAvW; first = false; }
            if (memOn) { if (!first) x += 8; x += sampleMemW; first = false; }
            if (diskOn) { if (!first) x += 8; x += diskLabelW + 3 + sampleRateW; first = false; }
            if (netOn) { if (!first) x += 8; x += arrowW + 3 + sampleRateW; first = false; }
            if (todayOn) { if (!first) x += 8; x += todayLabelW + 3 + sampleRateW; first = false; }
            if (extras.Count > 0)
            {
                if (!first) x += 8;
                for (int i = 0; i < extras.Count; i += 2)
                {
                    if (i > 0) x += 6;
                    float maxL = 0, maxV = 0;
                    for (int j = i; j < Math.Min(i + 2, extras.Count); j++)
                    {
                        var d = extras[j];
                        maxL = Math.Max(maxL, Measure(g, d.Label, fLabel));
                        maxV = Math.Max(maxV, Measure(g, d.Sample, fVal));
                    }
                    x += maxL + 3 + maxV;
                }
                first = false;
            }
            if (hrOn)
            {
                if (!first) x += 8;
                x += sampleHrW;
                first = false;
            }
            content = Math.Ceiling(x + 6);
        }

        _cachedCompactDip = content;
        _cachedFullDip = content + (chartOn ? 91 : 0);
        _widthSig = sig;
        return (_cachedFullDip, _cachedCompactDip);
    }

    /// <summary>任务栏缩略图用的总功率趋势 = CPU 功率 + GPU 功率（两路不等长时按尾部对齐）。</summary>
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

    // ---------- GDI+ 绘制 ----------

    private static Font MakeFont(string family, float pixelSize, FontStyle style = FontStyle.Regular)
        => new Font(family, pixelSize, style, GraphicsUnit.Pixel);

    private float DrawText(Graphics g, string text, Font font, Color color, float x, float yTop, float rowH, StringFormat sf = null)
    {
        sf ??= Sf;
        var m = g.MeasureString(text, font, new PointF(0, 0), sf);
        using var br = new SolidBrush(color);
        float y = yTop + (rowH - m.Height) / 2f;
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

        using var fLabel = MakeFont("Segoe UI", 10.4f * s, FontStyle.Bold);
        using var fVal = MakeFont("Segoe UI", 12f * s, FontStyle.Bold);
        using var fUnit = MakeFont("Segoe UI", 8.5f * s, FontStyle.Bold);
        using var fDiskLabel = MakeFont("Microsoft YaHei UI", 11f * s, FontStyle.Bold);
        using var fTag = MakeFont("Microsoft YaHei UI", 9.4f * s, FontStyle.Bold);

        float rightLimit = w - 6 * s;
        bool tpOn = TaskbarItems.IsOn(_cfg, "cpu_gpu");
        bool avOn = TaskbarItems.IsOn(_cfg, "load_volt");
        bool memOn = TaskbarItems.IsOn(_cfg, "memory");
        bool diskOn = TaskbarItems.IsOn(_cfg, "disk");
        bool netOn = TaskbarItems.IsOn(_cfg, "net");
        bool todayOn = TaskbarItems.IsOn(_cfg, "net_today");
        bool chartOn = TaskbarItems.IsOn(_cfg, "power_chart") && _mode == 2;
        bool hrOn = TaskbarItems.IsOn(_cfg, "band_hr");
        var extrasOn = EnabledExtras();

        RectangleF thumbRect = RectangleF.Empty;
        float tagW = 0, tagH = 22 * s;
        if (chartOn)
        {
            if (_tagVisible && !string.IsNullOrEmpty(_tagText))
            {
                tagW = Math.Min(104 * s, Measure(g, _tagText, fTag) + 12 * s);
                rightLimit -= tagW + 8 * s;
            }
            else
            {
                float tw = 84 * s, th = Math.Max(24 * s, h - 6 * s);
                thumbRect = new RectangleF(rightLimit - tw, (h - th) / 2f, tw, th);
                rightLimit = thumbRect.X - 5 * s;
            }
        }

        var clipState = g.Save();
        g.SetClip(new RectangleF(0, 0, Math.Max(1, rightLimit), h), CombineMode.Intersect);

        // 数值统一使用 fVal 字号；各列按最宽样本量出的宽度紧凑排布
        float sampleTempW = Measure(g, "100℃", fVal);
        float samplePowerW = Measure(g, "999W", fVal);
        float sampleAvW = Measure(g, "100% 1.39V", fVal);
        float sampleMemW = Measure(g, "128/256G", fVal);
        float sampleRateW = Measure(g, "999.9M", fVal);
        float labelW = Math.Max(Measure(g, "C", fLabel), Measure(g, "G", fLabel));
        float colonW = Measure(g, ":", fLabel);
        float diskLabelW = Math.Max(Measure(g, "读", fDiskLabel), Measure(g, "写", fDiskLabel));
        float todayLabelW = Math.Max(Measure(g, "今日↑", fDiskLabel), Measure(g, "今日↓", fDiskLabel));
        float arrowW = Math.Max(Measure(g, "↑", fLabel), Measure(g, "↓", fLabel));
        float heartLabelW = Measure(g, "♥ 心率", fLabel);
        float sampleHrW = Math.Max(heartLabelW, Measure(g, "188", fVal) + 2 * s + Measure(g, "BPM", fUnit));

        float x = 6 * s;
        bool first = true;
        float prevEnd = 0;
        var sepXs = new List<float>();
        void StartGroup(bool sep = true)
        {
            if (first) return;
            if (sep)
            {
                sepXs.Add(prevEnd + 4 * s);
                x = prevEnd + 8 * s;
            }
        }

        float col1X = 0, colonX = 0, tempX = 0, powerX = 0, col2X = 0, col3X = 0, col4X = 0, diskRateX = 0, col5X = 0, netRateX = 0, col6X = 0, todayRateX = 0, hrX = 0;
        if (tpOn)
        {
            col1X = x;
            colonX = col1X + labelW + 1 * s;
            tempX = colonX + colonW + 2 * s;
            powerX = tempX + sampleTempW + 2 * s;
            prevEnd = powerX + samplePowerW;
            x = prevEnd;
            first = false;
        }
        if (avOn)
        {
            if (!first)
            {
                if (tpOn) { x = prevEnd + 2 * s; } // 利用率电压与 CPU/GPU 同组，不画分隔线
                else StartGroup();
            }
            col2X = x;
            prevEnd = x + sampleAvW;
            x = prevEnd;
            first = false;
        }
        if (memOn)
        {
            StartGroup();
            col3X = x;
            prevEnd = x + sampleMemW;
            x = prevEnd;
            first = false;
        }
        if (diskOn)
        {
            StartGroup();
            col4X = x;
            diskRateX = x + diskLabelW + 3 * s;
            prevEnd = diskRateX + sampleRateW;
            x = prevEnd;
            first = false;
        }
        if (netOn)
        {
            StartGroup();
            col5X = x;
            netRateX = x + arrowW + 3 * s;
            prevEnd = netRateX + sampleRateW;
            x = prevEnd;
            first = false;
        }
        if (todayOn)
        {
            StartGroup();
            col6X = x;
            todayRateX = x + todayLabelW + 3 * s;
            prevEnd = todayRateX + sampleRateW;
            x = prevEnd;
            first = false;
        }

        // 附加参数：每列上下两行
        var extraCols = new List<(float x, float labelW, List<ExtraDef> items)>();
        if (extrasOn.Count > 0)
        {
            StartGroup();
            float ex = prevEnd + 8 * s;
            for (int i = 0; i < extrasOn.Count; i += 2)
            {
                if (i > 0) ex += 6 * s;
                float maxL = 0, maxV = 0;
                var items = new List<ExtraDef>();
                for (int j = i; j < Math.Min(i + 2, extrasOn.Count); j++)
                {
                    var d = extrasOn[j];
                    items.Add(d);
                    maxL = Math.Max(maxL, Measure(g, d.Label, fLabel));
                    maxV = Math.Max(maxV, Measure(g, d.Sample, fVal));
                }
                extraCols.Add((ex, maxL, items));
                ex += maxL + 3 * s + maxV;
            }
            prevEnd = ex;
            first = false;
        }

        // 蓝牙手环心率：上下两行居中显示，单位 BPM 由布局/提示说明
        if (hrOn)
        {
            StartGroup();
            hrX = x;
            prevEnd = x + sampleHrW;
            x = prevEnd;
            first = false;
        }

        float padV = 1.5f * s;
        float rowGap = 0.5f * s;
        float rowH = Math.Max(10 * s, (h - padV * 2 - rowGap) / 2f);
        float row1Top = padV;
        float row2Top = row1Top + rowH + rowGap;

        void DrawRow(float top, string label, Color labelColor, string temp, Color tempColor, string power,
            string diskLabel, Color diskColor, string diskRate, string arrow, Color arrowColor, string netRate)
        {
            if (tpOn)
            {
                // CPU / GPU：标签 + 对齐冒号 + 温度、功率（与其余数值统一字号）
                DrawText(g, label, fLabel, labelColor, col1X, top, rowH);
                DrawText(g, ":", fLabel, Hex("#5D6B7E"), colonX, top, rowH);
                DrawText(g, temp, fVal, tempColor, tempX, top, rowH);
                DrawText(g, power, fVal, Hex("#FFD166"), powerX, top, rowH);
            }
            if (diskOn)
            {
                // 磁盘读写列（放在网速左边）
                DrawText(g, diskLabel, fDiskLabel, diskColor, col4X, top, rowH);
                DrawText(g, diskRate, fVal, _netColor, diskRateX, top, rowH);
            }
            if (netOn)
            {
                // 网络上传下载列
                DrawText(g, arrow, fLabel, arrowColor, col5X, top, rowH);
                DrawText(g, netRate, fVal, _netColor, netRateX, top, rowH);
            }
        }

        DrawRow(row1Top, "C", Hex("#57A9FF"), _cpuTempText, _cpuColor, _cpuPowerText,
            "读", Hex("#B48CFF"), _readText, "↑", Hex("#B48CFF"), _upText);
        DrawRow(row2Top, "G", Hex("#3DDC97"), _gpuTempText, _gpuColor, _gpuPowerText,
            "写", Hex("#FFB454"), _writeText, "↓", Hex("#3DDC97"), _downText);

        // 今日累计上传/下载总量（字节）：上行今日上传，下行今日下载
        if (todayOn)
        {
            DrawText(g, "今日↑", fDiskLabel, Hex("#B48CFF"), col6X, row1Top, rowH);
            DrawText(g, _todayUpText, fVal, _netColor, todayRateX, row1Top, rowH);
            DrawText(g, "今日↓", fDiskLabel, Hex("#3DDC97"), col6X, row2Top, rowH);
            DrawText(g, _todayDownText, fVal, _netColor, todayRateX, row2Top, rowH);
        }

        // CPU / GPU 利用率与电压列（紧跟在温度/功率后面，同字号）
        if (avOn)
        {
            DrawText(g, _cpuAvText, fVal, Hex("#8AC7FF"), col2X, row1Top, rowH);
            DrawText(g, _gpuAvText, fVal, Hex("#7EE2B0"), col2X, row2Top, rowH);
        }

        // 内存列：上行物理内存，下行已提交内存（提交上限随系统动态变化）
        if (memOn)
        {
            DrawText(g, _memPhysText, fVal, Hex("#7DD3FC"), col3X, row1Top, rowH);
            DrawText(g, _memCommitText, fVal, Hex("#C4B5FD"), col3X, row2Top, rowH);
        }

        // 蓝牙手环心率：与顶栏悬浮看板一致，上下两行显示「♥ 心率」/「74 BPM」
        if (hrOn)
        {
            DrawText(g, "♥", fLabel, Hex("#FF6B8B"), hrX, row1Top, rowH);
            float heartGlyphW = Measure(g, "♥", fLabel);
            DrawText(g, "心率", fLabel, Hex("#8795A8"), hrX + heartGlyphW + 3 * s, row1Top, rowH);
            string hv = string.IsNullOrEmpty(_heartText) ? "--" : _heartText;
            bool hasHr = hv != "--";
            Color hc = hasHr ? Hex("#FF8FA3") : Hex("#7F90A8");
            float vw = DrawText(g, hv, fVal, hc, hrX, row2Top, rowH);
            if (hasHr)
                DrawText(g, "BPM", fUnit, Hex("#A9B6C8"), hrX + vw + 2 * s, row2Top, rowH);
            else
                DrawText(g, "BPM", fUnit, Hex("#7F90A8"), hrX + vw + 2 * s, row2Top, rowH);
        }

        // 附加参数列（主板 / CPU座 / VRM / PCH / 内存 / SSD / 显存）
        foreach (var c in extraCols)
        {
            for (int i = 0; i < c.items.Count; i++)
            {
                var d = c.items[i];
                float top = i == 0 ? row1Top : row2Top;
                DrawText(g, d.Label, fLabel, Hex("#7F90A8"), c.x, top, rowH);
                DrawText(g, ExtraText(d.Key), fVal, ExtraColor(d.Key), c.x + c.labelW + 3 * s, top, rowH);
            }
        }

        foreach (float sx in sepXs) DrawColSep(g, sx, h, s);

        g.Restore(clipState);

        if (_mode == 2 && chartOn)
        {
            if (tagW > 0)
            {
                float tx = w - 8 * s - tagW;
                var tr = new RectangleF(tx, (h - tagH) / 2f, tagW, tagH);
                using var tp = RoundRect(tr, 6 * s);
                using var tb = new SolidBrush(_tagBg);
                g.FillPath(tb, tp);
                var m = g.MeasureString(_tagText, fTag, new PointF(0, 0), Sf);
                using var fg = new SolidBrush(_tagFg);
                g.DrawString(_tagText, fTag, fg, tx + (tagW - m.Width) / 2f, (h - m.Height) / 2f, Sf);
            }
            else if (thumbRect.Width > 4)
            {
                DrawHistoryThumb(g, thumbRect, s);
            }
        }
    }

    private void DrawColSep(Graphics g, float x, float h, float s)
    {
        float half = Math.Max(4 * s, (h - 8 * s) / 2f);
        using var pen = new Pen(Hex("#263A52"), Math.Max(1f, s * 0.8f));
        g.DrawLine(pen, x, h / 2f - half, x, h / 2f + half);
    }

    private void DrawHistoryThumb(Graphics g, RectangleF r, float s)
    {
        using (var path = RoundRect(new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f), 5 * s))
        {
            using var bg = new SolidBrush(Hex("#0B1018"));
            g.FillPath(bg, path);
            using var pen = new Pen(Color.FromArgb(78, 86, 118, 158), Math.Max(1f, s));
            g.DrawPath(pen, path);
        }

        Color lineCol = Hex("#FFD166");
        using (var fLabel = MakeFont("Microsoft YaHei UI", 8.0f * s, FontStyle.Bold))
        using (var fVal = MakeFont("Segoe UI", 8.8f * s, FontStyle.Bold))
        {
            using var br = new SolidBrush(Color.FromArgb(190, 150, 176, 210));
            g.DrawString("C+G 功率", fLabel, br, r.X + 5 * s, r.Y + 1.4f * s, Sf);
            if (!string.IsNullOrEmpty(_totalPowerText) && _totalPowerText != "--W")
            {
                var vm = g.MeasureString(_totalPowerText, fVal, new PointF(0, 0), Sf);
                using var vb = new SolidBrush(lineCol);
                g.DrawString(_totalPowerText, fVal, vb, r.Right - 5 * s - vm.Width, r.Y + 0.8f * s, Sf);
            }
        }

        var vals = _powerTrend;
        if (vals == null || vals.Length < 2) return;
        const int thumbSlots = 90;
        int start = Math.Max(0, vals.Length - thumbSlots);
        int n = vals.Length - start;
        if (n < 2) return;
        double mn = vals[start], mx = vals[start];
        for (int i = start + 1; i < vals.Length; i++)
        {
            if (vals[i] < mn) mn = vals[i];
            if (vals[i] > mx) mx = vals[i];
        }
        if (mx - mn < 10)
        {
            double mid = (mx + mn) / 2;
            mn = Math.Max(0, mid - 5);
            mx = mid + 5;
        }
        else
        {
            double pad = (mx - mn) * 0.12;
            mn = Math.Max(0, mn - pad);
            mx += pad;
        }
        if (mx - mn < 0.5) { mx = mn + 1; }

        float padL = 5 * s, padR = 5 * s, top = 13.2f * s, bottom = r.Height - 3 * s;
        float stepX = (r.Width - padL - padR) / Math.Max(1, thumbSlots - 1);
        PointF Map(int idx)
        {
            double v = Math.Clamp(vals[start + idx], mn, mx);
            // 左侧固定为最新数据，较旧的数据依次排在右侧；满 90 个槽位后向右滚动
            int off = n - 1 - idx;
            float px = r.X + padL + stepX * off;
            float py = r.Y + bottom - (float)((v - mn) / (mx - mn)) * (bottom - top);
            return new PointF(px, py);
        }

        var fillPts = new List<PointF> { new(Map(0).X, r.Y + bottom), Map(0) };
        for (int i = 1; i < n; i++) fillPts.Add(Map(i));
        fillPts.Add(new PointF(Map(n - 1).X, r.Y + bottom));
        using (var fill = new LinearGradientBrush(new PointF(0, r.Y + top), new PointF(0, r.Y + bottom),
                   Color.FromArgb(86, lineCol), Color.FromArgb(6, lineCol)))
        {
            g.FillPolygon(fill, fillPts.ToArray());
        }

        var linePts = new List<PointF>();
        for (int i = 0; i < n; i++) linePts.Add(Map(i));
        using (var pen = new Pen(lineCol, Math.Max(1.2f, 1.4f * s)))
        {
            pen.LineJoin = LineJoin.Round;
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            g.DrawLines(pen, linePts.ToArray());
        }

        var last = linePts[linePts.Count - 1];
        float dr = 2.2f * s;
        using var dot = new SolidBrush(Color.FromArgb(255, 180, 84));
        using var dp = new Pen(Color.FromArgb(30, 20, 8), Math.Max(1f, s));
        g.FillEllipse(dot, last.X - dr, last.Y - dr, dr * 2, dr * 2);
        g.DrawEllipse(dp, last.X - dr, last.Y - dr, dr * 2, dr * 2);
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
    private static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr h, int idx);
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
    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }

    /// <summary>前台是否为全屏应用（含无边框全屏、最大化覆盖整块显示器、D3D 独占全屏），供信息条与悬停面板共用。</summary>
    public static bool IsForegroundFullscreen()
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            GetWindowThreadProcessId(fg, out uint pid);
            if (pid == (uint)Environment.ProcessId) return false;
            var cls = new System.Text.StringBuilder(64);
            GetClassName(fg, cls, cls.Capacity);
            string c = cls.ToString();
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd" || c == "MultitaskingViewFrame") return false;
            // D3D 独占全屏游戏由系统直接报告，不依赖窗口矩形
            try { if (SHQueryUserNotificationState(out int qs) == 0 && qs == 3) return true; } catch { }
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
            // 只要覆盖整块显示器就算全屏；普通最大化窗口底边到任务栏顶边（工作区）而不是屏幕底边，不会误判。
            bool covers = r.Left <= mr.Left + 1 && r.Top <= mr.Top + 1 && r.Right >= mr.Right - 1 && r.Bottom >= mr.Bottom - 1;
            return covers;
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
        try { _scanG?.Dispose(); } catch { }
        try { _scanBmp?.Dispose(); } catch { }
        _scanG = null; _scanBmp = null; _scanBuf = null; _scanSamples = null;
        try { Close(); } catch { }
        try { Dispose(); } catch { }
    }
}

