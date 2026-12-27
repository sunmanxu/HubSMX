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
    public static readonly SolidColorBrush Hot = Frozen("#FF5C5C");
    public static readonly SolidColorBrush HotSoft = Frozen("#40191B");
    public static readonly SolidColorBrush Track = Frozen("#1B2634");
    public static readonly SolidColorBrush ChipBg = Frozen("#18212E");
    public static readonly SolidColorBrush ChipHover = Frozen("#243247");
    public static readonly SolidColorBrush DimBg = Frozen("#1A212C");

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

public sealed class HistoryChart : FrameworkElement
{
    private double[] _cpu = Array.Empty<double>();
    private double[] _gpu = Array.Empty<double>();
    public double MinTemp { get; set; } = 20;
    public double MaxTemp { get; set; } = 105;
    public int Capacity { get; set; } = 400;

    public HistoryChart()
    {
        ClipToBounds = true;
    }

    public void Set(double[] cpu, double[] gpu)
    {
        _cpu = cpu ?? Array.Empty<double>();
        _gpu = gpu ?? Array.Empty<double>();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        const double padL = 26, padR = 8, padT = 6, padB = 16;
        double pw = Math.Max(1, w - padL - padR);
        double ph = Math.Max(1, h - padT - padB);
        double midX = padL + pw / 2;

        // 网格与刻度
        var gridPen = new Pen(UiPalette.Frozen("#1B2736"), 1);
        gridPen.Freeze();
        FormattedText Ft(string s, double size, Brush b) =>
            new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiPalette.NumTypeface, size, b, dpi);

        foreach (var tv in new double[] { 40, 70, 100 })
        {
            double y = padT + ph - ph * (tv - MinTemp) / (MaxTemp - MinTemp);
            if (y < padT - 0.5 || y > padT + ph + 0.5) continue;
            dc.DrawLine(gridPen, new Point(padL, y), new Point(padL + pw, y));
            var ft = Ft($"{tv:0}°", 9, UiPalette.Dim);
            dc.DrawText(ft, new Point(padL - 5 - ft.Width, y - ft.Height / 2));
        }

        var ftL = Ft("10 分钟前", 9, UiPalette.Dim);
        dc.DrawText(ftL, new Point(padL, h - ftL.Height - 1));
        var ftR = Ft("现在", 9, UiPalette.Dim);
        dc.DrawText(ftR, new Point(padL + pw - ftR.Width, h - ftR.Height - 1));

        void DrawSeries(double[] vals, Brush stroke)
        {
            if (vals == null || vals.Length < 2) return;
            double stepX = pw / Math.Max(1, Capacity - 1);
            int start = Math.Max(0, vals.Length - Capacity);
            int n = vals.Length - start;
            double xBase = padL + pw - (n - 1) * stepX;

            Point Map(int i)
            {
                double v = Math.Clamp(vals[start + i], MinTemp, MaxTemp);
                double x = xBase + i * stepX;
                double y = padT + ph - ph * (v - MinTemp) / (MaxTemp - MinTemp);
                return new Point(x, y);
            }

            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(Map(0), false, false);
                for (int i = 1; i < n; i++) g.LineTo(Map(i), true, true);
            }
            geo.Freeze();
            var pen = new Pen(stroke, 1.5) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            pen.Freeze();
            dc.DrawGeometry(null, pen, geo);
        }

        DrawSeries(_cpu, UiPalette.Accent);
        DrawSeries(_gpu, UiPalette.Ok);
    }
}

public sealed class Sparkline : FrameworkElement
{
    private double[] _values = Array.Empty<double>();
    public Brush Stroke { get; set; } = UiPalette.Accent;
    public Brush Fill { get; set; }
    public double? FixedMin { get; set; }
    public double? FixedMax { get; set; }
    public double Thickness { get; set; } = 1.6;

    public void Set(double[] values)
    {
        _values = values ?? Array.Empty<double>();
        InvalidateVisual();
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