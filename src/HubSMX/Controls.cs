using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace HubSMX;

public static class UiPalette
{
    public static readonly SolidColorBrush Bg = Frozen("#0B0E13");
    public static readonly SolidColorBrush Card = Frozen("#131923");
    public static readonly SolidColorBrush CardHi = Frozen("#18202C");
    public static readonly SolidColorBrush Line = Frozen("#223044");
    public static readonly SolidColorBrush Text = Frozen("#E9EEF6");
    public static readonly SolidColorBrush Sub = Frozen("#8795A8");
    public static readonly SolidColorBrush Dim = Frozen("#5D6B7E");
    public static readonly SolidColorBrush Accent = Frozen("#57A9FF");
    public static readonly SolidColorBrush AccentSoft = Frozen("#1E3A5C");
    public static readonly SolidColorBrush AccentDeep = Frozen("#2D6FD6");
    public static readonly SolidColorBrush Ok = Frozen("#3DDC97");
    public static readonly SolidColorBrush OkSoft = Frozen("#153A30");
    public static readonly SolidColorBrush Warn = Frozen("#FFB454");
    public static readonly SolidColorBrush Power = Frozen("#FFD166");
    public static readonly SolidColorBrush Purple = Frozen("#B48CFF");
    public static readonly SolidColorBrush Hot = Frozen("#FF5C5C");
    public static readonly SolidColorBrush HotSoft = Frozen("#40191B");
    public static readonly SolidColorBrush Track = Frozen("#1B2634");
    public static readonly SolidColorBrush ChipBg = Frozen("#18212E");
    public static readonly SolidColorBrush ChipHover = Frozen("#243247");
    public static readonly SolidColorBrush DimBg = Frozen("#1A212C");
    public static readonly SolidColorBrush RunningBlueSoft = Frozen("#22354A");
    public static readonly SolidColorBrush RunningBlue = Frozen("#86B0DA");

    public static SolidColorBrush Frozen(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex);
        b.Freeze();
        return b;
    }

    public static Brush TempBrush(double? temp)
    {
        if (!temp.HasValue) return Sub;
        if (temp.Value >= 85) return Hot;
        if (temp.Value >= 70) return Warn;
        return Text;
    }

    public static Brush TempFill(double? temp)
    {
        if (!temp.HasValue) return Track;
        if (temp.Value >= 85) return Hot;
        if (temp.Value >= 70) return Warn;
        return Accent;
    }

    public static readonly Typeface UiTypeface = new(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    public static readonly Typeface UiBold = new(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    public static readonly Typeface NumTypeface = new(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
}

public static class RateFormat
{
    /// <summary>任务栏用的极简速率：B / K / M / G。</summary>
    public static string Compact(double bps)
    {
        if (double.IsNaN(bps) || bps < 0) bps = 0;
        if (bps < 1024) return $"{bps:0}B";
        if (bps < 1048576) return $"{bps / 1024.0:0.#}K";
        if (bps < 1073741824) return $"{bps / 1048576.0:0.#}M";
        return $"{bps / 1073741824.0:0.#}G";
    }

    /// <summary>面板/说明用的速率带 /s。</summary>
    public static string PerSec(double bps) => Compact(bps) + "/s";

    /// <summary>累计字节量（今日上传/下载总量）：B / K / M / G / T，不带 /s。</summary>
    public static string CompactBytes(ulong bytes)
    {
        double v = bytes;
        if (v < 1024) return $"{v:0}B";
        if (v < 1048576) return $"{v / 1024.0:0.#}K";
        if (v < 1073741824) return $"{v / 1048576.0:0.#}M";
        if (v < 1099511627776) return $"{v / 1073741824.0:0.#}G";
        return $"{v / 1099511627776.0:0.#}T";
    }

    public static string Axis(double bps) => Compact(bps);
}

public sealed class HistoryChart : FrameworkElement
{
    private double[] _a = Array.Empty<double>();
    private double[] _b = Array.Empty<double>();
    private double[] _c = Array.Empty<double>();
    private DateTime[] _times = Array.Empty<DateTime>();

    /// <summary>true 时自动按数据最大值取整刻度；false 使用 MinY/MaxY。</summary>
    public bool AutoScale { get; set; }
    /// <summary>自动缩放时按此步长向上取整档位（0 表示使用默认 1/2/5 档位）。</summary>
    public double AutoStep { get; set; }
    public double MinY { get; set; } = 20;
    public double MaxY { get; set; } = 105;
    /// <summary>温度图固定 40/70/100 三档刻度；其它图按 0/中点/最大三档。</summary>
    public bool TempTicks { get; set; }
    public bool ShowB { get; set; } = true;
    public bool ShowC { get; set; }
    public string Unit { get; set; } = "℃";
    public Func<double, string> TickFormatter { get; set; }
    public Brush ColorA { get; set; } = UiPalette.Accent;
    public Brush ColorB { get; set; } = UiPalette.Ok;
    public Brush ColorC { get; set; } = UiPalette.Power;
    public int Capacity { get; set; } = 400;
    /// <summary>横轴显示的总时长（分钟），用于刻度与悬停时间换算。</summary>
    public int Minutes { get; set; } = 10;
    /// <summary>悬停提示里的曲线名称和数值格式化。</summary>
    public string LabelA { get; set; } = "A";
    public string LabelB { get; set; } = "B";
    public string LabelC { get; set; } = "C";
    public string HoverProcessA { get; set; }
    public string HoverProcessB { get; set; }
    public Func<double, string> ValueFormatter { get; set; }
    public event Action<DateTime> PointClicked;
    private double _hoverX = double.NaN;

    public HistoryChart()
    {
        ClipToBounds = true;
    }

    public void Set(double[] a, double[] b, double[] c = null, DateTime[] times = null)
    {
        _a = a ?? Array.Empty<double>();
        _b = b ?? Array.Empty<double>();
        _c = c ?? Array.Empty<double>();
        _times = times != null && times.Length == _a.Length ? times : Array.Empty<DateTime>();
        InvalidateVisual();
    }

    private bool TryGetClickTime(int srcIndex, double fallbackSecondsAgo, out DateTime utcTime)
    {
        if (_times.Length == _a.Length && srcIndex >= 0 && srcIndex < _times.Length)
        {
            utcTime = _times[srcIndex];
            return true;
        }
        utcTime = DateTime.UtcNow.AddSeconds(-Math.Max(0, fallbackSecondsAgo));
        return false;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        double x = e.GetPosition(this).X;
        if (double.IsNaN(_hoverX) || Math.Abs(x - _hoverX) > 0.5)
        {
            _hoverX = x;
            InvalidateVisual();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        double w = ActualWidth, h = ActualHeight;
        var pos = e.GetPosition(this);
        double padL = 34, padR = 8, padT = 6, padB = 20;
        double pw = Math.Max(1, w - padL - padR);
        double ph = Math.Max(1, h - padT - padB);
        if (_a.Length > 0 && pos.X >= padL && pos.X <= padL + pw && pos.Y >= padT && pos.Y <= padT + ph)
        {
            int start = Math.Max(0, _a.Length - Capacity);
            int n = _a.Length - start;
            double stepX = pw / Math.Max(1, Capacity - 1);
            if (n > 0 && pos.X <= padL + (n - 1) * stepX + stepX * 0.5)
            {
                int off = Math.Clamp((int)Math.Round((pos.X - padL) / stepX), 0, n - 1);
                int mins = Minutes <= 10 ? 10 : Minutes <= 30 ? 30 : 60;
                double sec = n <= 1 ? 0 : off * (mins * 60.0) / Math.Max(1, Capacity - 1);
                int src = _a.Length - 1 - off;
                TryGetClickTime(src, sec, out DateTime clickUtc);
                _hoverX = pos.X;
                InvalidateVisual();
                PointClicked?.Invoke(clickUtc);
                e.Handled = true;
            }
        }
        base.OnMouseLeftButtonDown(e);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (!double.IsNaN(_hoverX))
        {
            _hoverX = double.NaN;
            InvalidateVisual();
        }
        base.OnMouseLeave(e);
    }

    private static double NiceMax(double rawMax)
    {
        if (double.IsNaN(rawMax) || rawMax <= 0) return 1;
        double exp = Math.Pow(10, Math.Floor(Math.Log10(rawMax)));
        double f = rawMax / exp;
        double nf = f <= 1 ? 1 : f <= 2 ? 2 : f <= 5 ? 5 : 10;
        return nf * exp;
    }

    private static double NiceMaxRate(double rawMax)
    {
        if (double.IsNaN(rawMax) || rawMax <= 0) return 1024;
        double exp = Math.Pow(1024, Math.Floor(Math.Log(rawMax) / Math.Log(1024)));
        double f = rawMax / exp;
        double nf = f <= 1 ? 1 : f <= 2 ? 2 : f <= 5 ? 5 : f <= 10 ? 10 : f <= 20 ? 20 : 50;
        return nf * exp;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double padL = 34, padR = 8, padT = 6, padB = 20;
        double pw = Math.Max(1, w - padL - padR);
        double ph = Math.Max(1, h - padT - padB);
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

        var gridPen = new Pen(UiPalette.Frozen("#1B2736"), 1);
        gridPen.Freeze();
        FormattedText Ft(string s, double size, Brush b) =>
            new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiPalette.NumTypeface, size, b, dpi);

        double min, max;
        if (AutoScale)
        {
            min = 0;
            double rawMax = 0;
            foreach (var v in _a) if (v > rawMax) rawMax = v;
            if (ShowB) foreach (var v in _b) if (v > rawMax) rawMax = v;
            if (ShowC) foreach (var v in _c) if (v > rawMax) rawMax = v;
            if (AutoStep > 0)
                max = Math.Max(AutoStep, Math.Ceiling(rawMax / AutoStep) * AutoStep);
            else
                max = Unit == "B/s" ? NiceMaxRate(rawMax) : NiceMax(rawMax);
        }
        else
        {
            min = MinY;
            max = MaxY;
            if (max <= min) max = min + 1;
        }

        // 网格与 Y 轴刻度
        if (TempTicks)
        {
            foreach (var tv in new double[] { 40, 70, 100 })
            {
                double y = padT + ph - ph * (tv - min) / (max - min);
                if (y < padT - 0.5 || y > padT + ph + 0.5) continue;
                dc.DrawLine(gridPen, new Point(padL, y), new Point(padL + pw, y));
                var ft = Ft($"{tv:0}℃", 9, UiPalette.Dim);
                dc.DrawText(ft, new Point(padL - 5 - ft.Width, y - ft.Height / 2));
            }
        }
        else
        {
            var ticks = new[] { min, (min + max) / 2, max };
            foreach (var tv in ticks)
            {
                double y = padT + ph - ph * (tv - min) / (max - min);
                dc.DrawLine(gridPen, new Point(padL, y), new Point(padL + pw, y));
                string lbl = TickFormatter != null ? TickFormatter(tv) : $"{tv:0.#}{Unit}";
                var ft = Ft(lbl, 9, UiPalette.Dim);
                dc.DrawText(ft, new Point(padL - 5 - ft.Width, y - ft.Height / 2));
            }
        }

        // 横轴固定容量：左边是现在（最新），旧数据往右排；满一小时后新数据从左边进入、旧数据向右滚出
        var tickPen = new Pen(UiPalette.Frozen("#33455E"), 1);
        tickPen.Freeze();
        double axisY = padT + ph;
        int maxMins = Minutes <= 10 ? 10 : Minutes <= 30 ? 30 : 60;
        int startA = Math.Max(0, _a.Length - Capacity);
        int nA = _a.Length - startA;
        int tickStep = maxMins <= 10 ? 1 : maxMins <= 30 ? 5 : 10;
        int tickCount = maxMins / tickStep;
        for (int i = 0; i <= tickCount; i++)
        {
            double tx = padL + pw * i / (double)tickCount;
            dc.DrawLine(tickPen, new Point(tx, axisY), new Point(tx, axisY + 3));
        }
        var ftL = Ft("现在", 8.5, UiPalette.Dim);
        dc.DrawText(ftL, new Point(padL, h - ftL.Height - 1));
        for (int i = 1; i < tickCount; i++)
        {
            double tx = padL + pw * i / (double)tickCount;
            var ftm = Ft($"{i * tickStep}", 8.5, UiPalette.Dim);
            dc.DrawText(ftm, new Point(tx - ftm.Width / 2, h - ftm.Height - 1));
        }
        var ftR = Ft($"{maxMins}", 8.5, UiPalette.Dim);
        dc.DrawText(ftR, new Point(padL + pw - ftR.Width, h - ftR.Height - 1));

        double slotStep = pw / Math.Max(1, Capacity - 1);

        void DrawSeries(double[] vals, Brush stroke)
        {
            if (vals == null || vals.Length < 2 || nA < 2) return;
            int nB = Math.Min(vals.Length, Capacity);
            int maxOff = Math.Min(nB - 1, nA - 1);
            if (maxOff < 1) return;

            Point MapOff(int off)
            {
                double v = Math.Clamp(vals[vals.Length - 1 - off], min, max);
                double x = padL + off * slotStep;
                double y = padT + ph - ph * (v - min) / (max - min);
                return new Point(x, y);
            }

            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(MapOff(maxOff), false, false);
                for (int off = maxOff - 1; off >= 0; off--) g.LineTo(MapOff(off), true, true);
            }
            geo.Freeze();
            var pen = new Pen(stroke, 1.5) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            pen.Freeze();
            dc.DrawGeometry(null, pen, geo);
        }

        DrawSeries(_a, ColorA);
        if (ShowB) DrawSeries(_b, ColorB);
        if (ShowC) DrawSeries(_c, ColorC);

        // 最新采样点标记：左端固定为“现在”，每条曲线在最左侧放一个对应颜色的小圆点
        var dotRing = new Pen(UiPalette.Frozen("#0D141E"), 1);
        dotRing.Freeze();
        void DrawEndpointDot(double[] vals, Brush fill)
        {
            if (vals == null || vals.Length == 0 || nA < 1) return;
            double raw = vals[vals.Length - 1];
            if (double.IsNaN(raw) || double.IsInfinity(raw)) return;
            double v = Math.Clamp(raw, min, max);
            double y = padT + ph - ph * (v - min) / (max - min);
            dc.DrawEllipse(fill, dotRing, new Point(padL, y), 2.8, 2.8);
        }
        DrawEndpointDot(_a, ColorA);
        if (ShowB) DrawEndpointDot(_b, ColorB);
        if (ShowC) DrawEndpointDot(_c, ColorC);

        // 鼠标悬停：显示对应时刻的读数
        double curveEndX = padL + Math.Max(0, nA - 1) * slotStep;
        if (!double.IsNaN(_hoverX) && _hoverX >= padL && _hoverX <= curveEndX + slotStep * 0.5)
        {
            if (_a.Length > 0)
            {
                if (nA > 0)
                {
                    int off = nA <= 1 ? 0 : Math.Clamp((int)Math.Round((_hoverX - padL) / slotStep), 0, nA - 1);
                    int src = _a.Length - 1 - off;
                    double hx = padL + off * slotStep;
                    double rawA = _a[Math.Min(src, _a.Length - 1)];
                    double va = Math.Clamp(rawA, min, max);
                    double ya = padT + ph - ph * (va - min) / (max - min);

                    var hoverPen = new Pen(UiPalette.Sub, 1) { DashStyle = new DashStyle(new double[] { 3, 3 }, 0) };
                    hoverPen.Freeze();
                    dc.DrawLine(hoverPen, new Point(hx, padT), new Point(hx, padT + ph));
                    dc.DrawEllipse(ColorA, null, new Point(hx, ya), 2.4, 2.4);
                    double? vb = null, yb = null;
                    double rawB = 0;
                    int idxB = _b.Length - 1 - off;
                    if (ShowB && idxB >= 0 && idxB < _b.Length)
                    {
                        rawB = _b[idxB];
                        vb = Math.Clamp(rawB, min, max);
                        yb = padT + ph - ph * (vb.Value - min) / (max - min);
                        dc.DrawEllipse(ColorB, null, new Point(hx, yb.Value), 2.4, 2.4);
                    }
                    double? vc = null, yc = null;
                    double rawC = 0;
                    int idxC = _c.Length - 1 - off;
                    if (ShowC && idxC >= 0 && idxC < _c.Length)
                    {
                        rawC = _c[idxC];
                        vc = Math.Clamp(rawC, min, max);
                        yc = padT + ph - ph * (vc.Value - min) / (max - min);
                        dc.DrawEllipse(ColorC, null, new Point(hx, yc.Value), 2.4, 2.4);
                    }

                    double sec = nA <= 1 ? 0 : off * (maxMins * 60.0) / Math.Max(1, Capacity - 1);
                    if (_times.Length == _a.Length && _times.Length > 0 && src >= 0 && src < _times.Length)
                        sec = Math.Max(0, (_times[_times.Length - 1] - _times[src]).TotalSeconds);
                    string time = sec < 2 ? "现在" : sec < 60 ? $"{sec:0}秒前" : $"{(int)(sec / 60)}分{(int)(sec % 60):00}秒前";
                    var fTime = Ft(time, 8.5, UiPalette.Sub);
                    var fA = Ft($"{LabelA} {(ValueFormatter != null ? ValueFormatter(_a[Math.Min(src, _a.Length - 1)]) : $"{_a[Math.Min(src, _a.Length - 1)]:0.#}{Unit}")}", 9.5, ColorA);
                    FormattedText fB = null;
                    if (vb.HasValue)
                        fB = Ft($"{LabelB} {(ValueFormatter != null ? ValueFormatter(vb.Value) : $"{vb.Value:0.#}{Unit}")}", 9.5, ColorB);
                    FormattedText fC = null;
                    if (vc.HasValue)
                        fC = Ft($"{LabelC} {(ValueFormatter != null ? ValueFormatter(rawC) : $"{rawC:0.#}{Unit}")}", 9.5, ColorC);
                    var extras = new List<FormattedText>();
                    if (!string.IsNullOrWhiteSpace(HoverProcessA)) extras.Add(Ft(HoverProcessA, 8.5, UiPalette.Sub));
                    if (!string.IsNullOrWhiteSpace(HoverProcessB)) extras.Add(Ft(HoverProcessB, 8.5, UiPalette.Sub));
                    double boxW = Math.Max(fTime.Width, Math.Max(fA.Width, Math.Max(fB != null ? fB.Width : 0, fC != null ? fC.Width : 0))) + 14;
                    foreach (var e in extras) boxW = Math.Max(boxW, e.Width + 14);
                    double boxH = fTime.Height + fA.Height + (fB != null ? fB.Height : 0) + (fC != null ? fC.Height : 0) + 11;
                    foreach (var e in extras) boxH += e.Height + 1;
                    double bx = hx + 8;
                    if (bx + boxW > w - 3) bx = hx - 8 - boxW;
                    bx = Math.Clamp(bx, 3, Math.Max(3, w - boxW - 3));
                    double by = padT + 1;
                    var bgBrush = new SolidColorBrush(Color.FromArgb(245, 15, 22, 32));
                    bgBrush.Freeze();
                    var borderPen = new Pen(UiPalette.Frozen("#33455E"), 1);
                    borderPen.Freeze();
                    dc.DrawRoundedRectangle(bgBrush, borderPen, new Rect(bx, by, boxW, boxH), 5, 5);
                    double tx = bx + 7, ty = by + 4;
                    dc.DrawText(fTime, new Point(tx, ty)); ty += fTime.Height + 1;
                    if (fC != null) { dc.DrawText(fC, new Point(tx, ty)); ty += fC.Height + 1; }
                    dc.DrawText(fA, new Point(tx, ty)); ty += fA.Height + 1;
                    if (fB != null) { dc.DrawText(fB, new Point(tx, ty)); ty += fB.Height + 1; }
                    foreach (var e in extras) { dc.DrawText(e, new Point(tx, ty)); ty += e.Height + 1; }
                }
            }
        }
    }
}

public sealed class Sparkline : FrameworkElement
{
    private double[] _values = Array.Empty<double>();
    private Brush _stroke = UiPalette.Accent;
    public Brush Stroke { get => _stroke; set { if (!ReferenceEquals(_stroke, value)) { _stroke = value; InvalidateVisual(); } } }
    public Brush Fill { get; set; }
    public double? FixedMin { get; set; }
    public double? FixedMax { get; set; }
    public double Thickness { get; set; } = 1.6;

    public void Set(double[] values)
    {
        var next = values ?? Array.Empty<double>();
        bool same = next.Length == _values.Length;
        if (same)
        {
            for (int i = 0; i < next.Length; i++)
                if (next[i] != _values[i]) { same = false; break; }
        }
        _values = next;
        if (!same) InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        var vals = _values;
        if (vals.Length < 2) return;

        double min = FixedMin ?? vals.Min();
        double max = FixedMax ?? vals.Max();
        if (max - min < 1) max = min + 1;
        double padY = 3, padX = 1.5;

        Point Map(int i)
        {
            double x = padX + (w - padX * 2) * i / (vals.Length - 1);
            double y = h - padY - (h - padY * 2) * (vals[i] - min) / (max - min);
            return new Point(x, y);
        }

        var line = new StreamGeometry();
        using (var g = line.Open())
        {
            g.BeginFigure(Map(0), false, false);
            for (int i = 1; i < vals.Length; i++) g.LineTo(Map(i), true, true);
        }
        line.Freeze();

        if (Fill != null)
        {
            var area = new StreamGeometry();
            using (var g = area.Open())
            {
                g.BeginFigure(new Point(Map(0).X, h), true, true);
                g.LineTo(Map(0), false, false);
                for (int i = 1; i < vals.Length; i++) g.LineTo(Map(i), true, true);
                g.LineTo(new Point(Map(vals.Length - 1).X, h), false, false);
            }
            area.Freeze();
            dc.DrawGeometry(Fill, null, area);
        }

        var pen = new Pen(Stroke, Thickness) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        dc.DrawGeometry(null, pen, line);

        var last = Map(vals.Length - 1);
        dc.DrawEllipse(Stroke, null, last, 2.2, 2.2);
    }
}

public sealed class PwmSlider : FrameworkElement
{
    public double Min { get; set; } = 0;
    public double Max { get; set; } = 100;
    public double Value { get; set; } = 50;
    public Brush Accent { get; set; } = UiPalette.Accent;
    public Brush AccentFill { get; set; }
    public bool Interactive { get; set; } = true;
    public event Action<double> ValueChanged;
    private bool _down;
    /// <summary>鼠标左键按住拖动中（用于外部亮度回读时避让，别抢用户正在拖的滑块）。</summary>
    public bool Dragging => _down;

    public PwmSlider()
    {
        Height = 24;
        Cursor = Cursors.Hand;
        SnapsToDevicePixels = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        double th = 6;
        double cy = h / 2;
        double r = th / 2;
        double pad = 10;
        double tw = Math.Max(1, w - pad * 2);
        var trackRect = new Rect(pad, cy - r, tw, th);
        dc.DrawRoundedRectangle(UiPalette.Track, null, trackRect, r, r);
        double frac = Math.Clamp((Value - Min) / Math.Max(0.0001, Max - Min), 0, 1);
        if (frac > 0)
        {
            var fill = AccentFill ?? Accent;
            dc.DrawRoundedRectangle(fill, null, new Rect(pad, cy - r, Math.Max(th, tw * frac), th), r, r);
        }
        double x = pad + tw * frac;
        dc.DrawEllipse(UiPalette.Text, null, new Point(x, cy), 7, 7);
        var pen = new Pen(Accent, 3);
        pen.Freeze();
        dc.DrawEllipse(null, pen, new Point(x, cy), 6.2, 6.2);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!Interactive) return;
        _down = true;
        CaptureMouse();
        UpdateFromX(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!_down) return;
        UpdateFromX(e.GetPosition(this).X);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!_down) return;
        _down = false;
        ReleaseMouseCapture();
        UpdateFromX(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        _down = false;
        base.OnLostMouseCapture(e);
    }

    private void UpdateFromX(double x)
    {
        double w = ActualWidth;
        if (w <= 0) return;
        double pad = 10;
        double tw = Math.Max(1, w - pad * 2);
        double frac = Math.Clamp((x - pad) / tw, 0, 1);
        double v = Math.Round(Min + (Max - Min) * frac);
        v = Math.Clamp(v, Min, Max);
        if (Math.Abs(v - Value) < 0.01) return;
        Value = v;
        InvalidateVisual();
        ValueChanged?.Invoke(v);
    }
}