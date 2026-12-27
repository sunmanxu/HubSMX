using System;
using System.Windows;
using System.Windows.Media;

namespace HubSMX;

public sealed class MeterBar : FrameworkElement
{
    public double Value = 0;          // 0..100
    public double Max = 100;
    public Brush Fill = UiPalette.Accent;

    public void Set(double value, Brush fill)
    {
        Value = value;
        Fill = fill ?? UiPalette.Accent;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        double r = h / 2;
        dc.DrawRoundedRectangle(UiPalette.Track, null, new Rect(0, 0, w, h), r, r);
        double frac = Math.Clamp(Value / Math.Max(0.0001, Max), 0, 1);
        if (frac > 0.005)
            dc.DrawRoundedRectangle(Fill, null, new Rect(0, 0, Math.Max(h, w * frac), h), r, r);
    }
}