using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace HubSMX;

public sealed class CurveGraph : FrameworkElement
{
    public List<CurvePoint> Points = new();
    public bool Interactive = true;
    public double? LiveTemp;
    public double? LivePwm;
    public Brush Accent = UiPalette.Accent;
    public event Action PointsChanged;
    public event Action SelectionChanged;

    private int _drag = -1;
    private int _selected = -1;
    private Point _downPos;
    private double _downT, _downP;
    private List<double> _dragStartP = new();

    public const double TMin = 30, TMax = 95, PMin = 0, PMax = 100;
    public const int MaxPoints = 12;
    private const double PadL = 34, PadR = 14, PadT = 12, PadB = 24;
    private const double HitRadius = 22;

    public int SelectedIndex
    {
        get => _selected;
        set
        {
            int v = value >= 0 && value < Points.Count ? value : -1;
            if (_selected == v) return;
            _selected = v;
            InvalidateVisual();
        }
    }

    public CurveGraph()
    {
        Focusable = false;
        ClipToBounds = true;
        Cursor = Cursors.Cross;
    }

    private Rect Plot => new(PadL, PadT, Math.Max(1, ActualWidth - PadL - PadR), Math.Max(1, ActualHeight - PadT - PadB));

    private Point Map(double t, double p)
    {
        var r = Plot;
        double x = r.Left + r.Width * (Math.Clamp(t, TMin, TMax) - TMin) / (TMax - TMin);
        double y = r.Bottom - r.Height * (Math.Clamp(p, PMin, PMax) - PMin) / (PMax - PMin);
        return new Point(x, y);
    }

    private (double T, double P) Invert(Point pt)
    {
        var r = Plot;
        double t = TMin + (pt.X - r.Left) / r.Width * (TMax - TMin);
        double p = PMin + (r.Bottom - pt.Y) / r.Height * (PMax - PMin);
        return (t, p);
    }

    private int Hit(Point pos)
    {
        int best = -1;
        double bestD = HitRadius;
        for (int i = 0; i < Points.Count; i++)
        {
            var pp = Map(Points[i].T, Points[i].P);
            double d = Math.Sqrt((pp.X - pos.X) * (pp.X - pos.X) + (pp.Y - pos.Y) * (pp.Y - pos.Y));
            if (d < bestD) { bestD = d; best = i; }
        }
        return best;
    }

    public void NotifySelectionChanged() => SelectionChanged?.Invoke();

    public void SetSelected(int idx)
    {
        if (idx < 0 || idx >= Points.Count) idx = -1;
        if (_selected == idx) return;
        _selected = idx;
        InvalidateVisual();
        SelectionChanged?.Invoke();
    }

    /// <summary>把选中点的温度/占空比改成指定值（自动夹在相邻点与坐标范围之间）。</summary>
    public bool SetSelectedValue(double? t, double? p)
    {
        int i = _selected;
        if (i < 0 || i >= Points.Count) return false;
        double nt = Points[i].T, np = Points[i].P;
        if (t.HasValue)
        {
            double lo = i > 0 ? Points[i - 1].T + 1 : TMin;
            double hi = i < Points.Count - 1 ? Points[i + 1].T - 1 : TMax;
            if (lo > hi) lo = hi;
            nt = Math.Clamp(Math.Round(t.Value), lo, hi);
        }
        if (p.HasValue) np = Math.Clamp(Math.Round(p.Value), PMin, PMax);
        if (Math.Abs(nt - Points[i].T) < 0.01 && Math.Abs(np - Points[i].P) < 0.01) return false;
        Points[i].T = nt;
        if (p.HasValue) PropagateP(i, np, null);
        InvalidateVisual();
        PointsChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// 设置第 index 点占空比并联动前后点：更早的点最高只能到 value，更晚的点最低只能到 value（齐平）。
    /// baseP 不为空时以拖动开始前的快照为基准，拖动过程中往回拖可以恢复相邻点。
    /// </summary>
    private void PropagateP(int index, double value, IReadOnlyList<double> baseP)
    {
        for (int j = 0; j < Points.Count; j++)
        {
            double orig = baseP != null && j < baseP.Count ? baseP[j] : Points[j].P;
            if (j == index) Points[j].P = value;
            else if (j < index) Points[j].P = Math.Min(orig, value);
            else Points[j].P = Math.Max(orig, value);
        }
    }

    private bool PropagatePAndCheckChanged(int index, double value, IReadOnlyList<double> baseP)
    {
        bool changed = false;
        for (int j = 0; j < Points.Count; j++)
        {
            double orig = baseP != null && j < baseP.Count ? baseP[j] : Points[j].P;
            double np = j == index ? value : (j < index ? Math.Min(orig, value) : Math.Max(orig, value));
            if (Math.Abs(Points[j].P - np) >= 0.01) changed = true;
            Points[j].P = np;
        }
        return changed;
    }

    public bool RemoveSelected()
    {
        int i = _selected;
        if (i < 0 || i >= Points.Count || Points.Count <= 2) return false;
        Points.RemoveAt(i);
        _selected = Math.Min(i, Points.Count - 1);
        InvalidateVisual();
        PointsChanged?.Invoke();
        SelectionChanged?.Invoke();
        return true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        var r = Plot;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        dc.DrawRoundedRectangle(UiPalette.Frozen("#0D131C"), null, new Rect(0, 0, w, h), 12, 12);
        var gridPen = new Pen(UiPalette.Frozen("#1B2736"), 1);
        gridPen.Freeze();
        var labelBrush = UiPalette.Dim;

        FormattedText Ft(string s, double size, Brush b, FontWeight? weight = null)
        {
            return new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                weight.HasValue ? UiPalette.UiBold : UiPalette.NumTypeface, size, b, dpi);
        }

        // 网格与刻度
        foreach (var t in new double[] { 30, 45, 60, 75, 90 })
        {
            var x = Map(t, 0).X;
            dc.DrawLine(gridPen, new Point(x, r.Top), new Point(x, r.Bottom));
            var ft = Ft($"{t:0}℃", 10, labelBrush);
            dc.DrawText(ft, new Point(x - ft.Width / 2, r.Bottom + 5));
        }
        foreach (var p in new double[] { 0, 25, 50, 75, 100 })
        {
            var y = Map(TMin, p).Y;
            dc.DrawLine(gridPen, new Point(r.Left, y), new Point(r.Right, y));
            var ft = Ft($"{p:0}", 10, labelBrush);
            dc.DrawText(ft, new Point(PadL - 6 - ft.Width, y - ft.Height / 2));
        }
        if (Points.Count < 2) return;

        // 曲线（两侧水平延伸到图边）
        var line = new StreamGeometry();
        using (var g = line.Open())
        {
            g.BeginFigure(Map(TMin, Points[0].P), false, false);
            foreach (var pt in Points) g.LineTo(Map(pt.T, pt.P), true, true);
            g.LineTo(Map(TMax, Points[Points.Count - 1].P), true, true);
        }
        line.Freeze();

        var area = new StreamGeometry();
        using (var g = area.Open())
        {
            g.BeginFigure(new Point(r.Left, r.Bottom), true, true);
            g.LineTo(Map(TMin, Points[0].P), false, false);
            foreach (var pt in Points) g.LineTo(Map(pt.T, pt.P), true, true);
            g.LineTo(Map(TMax, Points[Points.Count - 1].P), true, true);
            g.LineTo(new Point(r.Right, r.Bottom), false, false);
        }
        area.Freeze();

        var fillBrush = new LinearGradientBrush(Color.FromArgb(70, 87, 169, 255), Color.FromArgb(6, 87, 169, 255), 90);
        fillBrush.Freeze();
        dc.DrawGeometry(fillBrush, null, area);

        var pen = new Pen(Accent, 2.2) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.DrawGeometry(null, pen, line);

        // 实时工作点
        if (LiveTemp.HasValue && LivePwm.HasValue)
        {
            var lp = Map(LiveTemp.Value, LivePwm.Value);
            var dash = new DashStyle(new double[] { 3, 3 }, 0);
            var lpen = new Pen(UiPalette.Frozen("#99E09A3A"), 1.2) { DashStyle = dash };
            lpen.Freeze();
            dc.DrawLine(lpen, new Point(lp.X, r.Top), new Point(lp.X, r.Bottom));
            dc.DrawEllipse(UiPalette.Warn, null, lp, 4.5, 4.5);
        }

        // 控制点
        for (int i = 0; i < Points.Count; i++)
        {
            var pp = Map(Points[i].T, Points[i].P);
            bool active = i == _drag || i == _selected;
            dc.DrawEllipse(active ? Accent : UiPalette.Frozen("#0E141E"), null, pp, active ? 8 : 6.5, active ? 8 : 6.5);
            var kp = new Pen(Accent, 2.4);
            kp.Freeze();
            dc.DrawEllipse(null, kp, pp, 6.5, 6.5);
        }

        // 选中点数值气泡
        if (_selected >= 0 && _selected < Points.Count)
        {
            var pt = Points[_selected];
            var pp = Map(pt.T, pt.P);
            string label = $"{pt.T:0}℃ · {pt.P:0}%";
            var ft = Ft(label, 10, Brushes.White, FontWeights.SemiBold);
            double bw = ft.Width + 12, bh = ft.Height + 6;
            double bx = pp.X - bw / 2;
            double by = pp.Y - 14 - bh;
            if (by < r.Top + 2) by = pp.Y + 12;
            bx = Math.Clamp(bx, r.Left + 2, Math.Max(r.Left + 2, r.Right - bw - 2));
            dc.DrawRoundedRectangle(UiPalette.Frozen("#E62D6FD6"), null, new Rect(bx, by, bw, bh), 5, 5);
            dc.DrawText(ft, new Point(bx + 6, by + 3));
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!Interactive || Points.Count == 0) return;
        var pos = e.GetPosition(this);
        int hit = Hit(pos);
        if (hit >= 0)
        {
            SetSelected(hit);
            BeginDrag(hit, pos);
            e.Handled = true;
            return;
        }

        // 点在空白绘图区：新增一个点并开始拖动
        var r = Plot;
        if (!r.Contains(pos) || Points.Count >= MaxPoints) return;
        var (tt, pp) = Invert(pos);
        double nt = Math.Clamp(Math.Round(tt), TMin, TMax);
        // 与相邻点至少间隔 1℃
        for (int i = 0; i < Points.Count; i++)
            if (Math.Abs(Points[i].T - nt) < 1.0) return;

        int ins = 0;
        while (ins < Points.Count && Points[ins].T < nt) ins++;
        double np = Math.Clamp(Math.Round(pp), PMin, PMax);
        Points.Insert(ins, new CurvePoint(nt, np));
        // 新点也会联动前后点，保证曲线不下降（最多齐平）
        PropagateP(ins, np, null);
        _selected = ins;
        InvalidateVisual();
        SelectionChanged?.Invoke();
        PointsChanged?.Invoke();
        BeginDrag(ins, pos);
        e.Handled = true;
    }

    private void BeginDrag(int index, Point pos)
    {
        _drag = index;
        _downPos = pos;
        _downT = Points[index].T;
        _downP = Points[index].P;
        _dragStartP = Points.Select(p => p.P).ToList();
        CaptureMouse();
        InvalidateVisual();
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        if (!Interactive || Points.Count <= 2) return;
        var pos = e.GetPosition(this);
        int hit = Hit(pos);
        if (hit < 0) return;
        Points.RemoveAt(hit);
        _selected = Math.Min(hit, Points.Count - 1);
        InvalidateVisual();
        PointsChanged?.Invoke();
        SelectionChanged?.Invoke();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_drag < 0) return;
        var pos = e.GetPosition(this);
        var mods = Keyboard.Modifiers;
        bool fine = (mods & ModifierKeys.Control) == ModifierKeys.Control;
        bool lockAxis = (mods & ModifierKeys.Shift) == ModifierKeys.Shift;

        double lo = _drag > 0 ? Points[_drag - 1].T + 1 : TMin;
        double hi = _drag < Points.Count - 1 ? Points[_drag + 1].T - 1 : TMax;
        if (lo > hi) lo = hi = Math.Clamp(lo, TMin, TMax);
        double nt, np;
        if (lockAxis)
        {
            double dx = Math.Abs(pos.X - _downPos.X), dy = Math.Abs(pos.Y - _downPos.Y);
            if (dx >= dy)
            {
                var (t, _) = Invert(pos);
                nt = Math.Clamp(Math.Round(t), lo, hi);
                np = _downP;
            }
            else
            {
                var (_, p) = Invert(pos);
                nt = _downT;
                np = Math.Clamp(Math.Round(p), PMin, PMax);
            }
        }
        else
        {
            var (t, p) = Invert(pos);
            if (fine)
            {
                nt = Math.Clamp(Math.Round(t * 2) / 2, lo, hi);
                np = Math.Clamp(Math.Round(p), PMin, PMax);
            }
            else
            {
                nt = Math.Clamp(Math.Round(t), lo, hi);
                np = Math.Clamp(Math.Round(p), PMin, PMax);
            }
        }
        np = Math.Clamp(np, PMin, PMax);

        bool changed = Math.Abs(nt - Points[_drag].T) >= 0.01;
        if (PropagatePAndCheckChanged(_drag, np, _dragStartP)) changed = true;
        Points[_drag].T = nt;
        if (!changed) return;
        InvalidateVisual();
        PointsChanged?.Invoke();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_drag < 0) return;
        _drag = -1;
        ReleaseMouseCapture();
        InvalidateVisual();
        e.Handled = true;
    }
}