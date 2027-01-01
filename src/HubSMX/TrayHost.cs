using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace HubSMX;

internal static class TrayMenuColors
{
    public static readonly Color Bg = Color.FromArgb(17, 24, 36);
    public static readonly Color BgTop = Color.FromArgb(22, 32, 48);
    public static readonly Color BgBottom = Color.FromArgb(13, 19, 30);
    public static readonly Color Border = Color.FromArgb(52, 71, 96);
    public static readonly Color BorderSoft = Color.FromArgb(33, 47, 67);
    public static readonly Color Text = Color.FromArgb(228, 237, 247);
    public static readonly Color Muted = Color.FromArgb(148, 165, 187);
    public static readonly Color Divider = Color.FromArgb(42, 57, 78);
    public static readonly Color HoverTop = Color.FromArgb(42, 68, 104);
    public static readonly Color HoverBottom = Color.FromArgb(31, 51, 80);
    public static readonly Color Hover = Color.FromArgb(37, 59, 88);
    public static readonly Color HoverPrimaryTop = Color.FromArgb(62, 132, 238);
    public static readonly Color HoverPrimaryBottom = Color.FromArgb(40, 99, 204);
    public static readonly Color HoverPrimary = Color.FromArgb(45, 111, 214);
    public static readonly Color PrimaryBg = Color.FromArgb(23, 38, 61);
    public static readonly Color PrimaryBorder = Color.FromArgb(42, 72, 112);
    public static readonly Color HoverDangerTop = Color.FromArgb(96, 45, 54);
    public static readonly Color HoverDangerBottom = Color.FromArgb(70, 32, 40);
    public static readonly Color HoverDanger = Color.FromArgb(82, 38, 46);
}

internal sealed class TrayMenu : ContextMenuStrip
{
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    public TrayMenu()
    {
        BackColor = TrayMenuColors.Bg;
        ForeColor = TrayMenuColors.Text;
        Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Regular, GraphicsUnit.Point);
        ShowImageMargin = false;
        ShowCheckMargin = false;
        DropShadowEnabled = true;
        Renderer = new TrayMenuRenderer();
        Padding = new Padding(7);
        MinimumSize = new Size(210, 0);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyRoundedRegion();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        ApplyRoundedRegion();
        KeepAboveTaskbar();
    }

    /// <summary>托盘菜单位于任务栏上方并强制置顶，避免被 Win11 置顶任务栏压住。</summary>
    private void KeepAboveTaskbar()
    {
        try
        {
            var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            int x = Left, y = Top;
            if (y + Height > wa.Bottom) y = wa.Bottom - Height;
            if (y < wa.Top) y = wa.Top;
            if (x < wa.Left) x = wa.Left;
            if (x + Width > wa.Right) x = wa.Right - Width;
            if (x != Left || y != Top) Location = new Point(x, y);
            SetWindowPos(Handle, HwndTopmost, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
            ApplyRoundedRegion();
        }
        catch { }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        ApplyRoundedRegion();
    }

    private void ApplyRoundedRegion()
    {
        if (!IsHandleCreated || Width <= 0 || Height <= 0) return;
        using var path = TrayHost.RoundedRect(new RectangleF(0, 0, Width, Height), 12);
        var r = new Region(path);
        var old = Region;
        Region = r;
        old?.Dispose();
    }
}

internal sealed class TrayMenuRenderer : ToolStripProfessionalRenderer
{
    public TrayMenuRenderer() : base(new TrayMenuColorTable())
    {
        RoundedEdges = false;
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(0, 0, e.AffectedBounds.Width, e.AffectedBounds.Height);
        using var bg = new LinearGradientBrush(rect, TrayMenuColors.BgTop, TrayMenuColors.BgBottom, LinearGradientMode.Vertical);
        g.FillRectangle(bg, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var outer = new RectangleF(0.5f, 0.5f, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
        using var path = TrayHost.RoundedRect(outer, 11.5f);
        using var border = new LinearGradientBrush(outer, Color.FromArgb(72, 98, 132), TrayMenuColors.BorderSoft, LinearGradientMode.Vertical);
        using var pen = new Pen(border, 1);
        g.DrawPath(pen, path);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Enabled) return;
        string tag = e.Item.Tag as string;
        bool selected = e.Item.Selected;
        if (!selected && tag != "primary") return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(0.5f, 0.5f, e.Item.Width - 1, e.Item.Height - 1);
        using var path = TrayHost.RoundedRect(r, 8);
        if (!selected)
        {
            using var brush = new SolidBrush(TrayMenuColors.PrimaryBg);
            using var pen = new Pen(TrayMenuColors.PrimaryBorder, 1);
            g.FillPath(brush, path);
            g.DrawPath(pen, path);
            return;
        }
        Color top = tag == "danger" ? TrayMenuColors.HoverDangerTop
            : tag == "primary" ? TrayMenuColors.HoverPrimaryTop
            : TrayMenuColors.HoverTop;
        Color bottom = tag == "danger" ? TrayMenuColors.HoverDangerBottom
            : tag == "primary" ? TrayMenuColors.HoverPrimaryBottom
            : TrayMenuColors.HoverBottom;
        using var fill = new LinearGradientBrush(r, top, bottom, LinearGradientMode.Vertical);
        g.FillPath(fill, path);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        string tag = e.Item.Tag as string;
        Color color;
        if (!e.Item.Enabled) color = TrayMenuColors.Muted;
        else if (e.Item.Selected) color = tag == "danger" ? Color.FromArgb(255, 222, 222) : Color.White;
        else color = tag == "danger" ? Color.FromArgb(244, 160, 164)
            : tag == "primary" ? Color.FromArgb(224, 238, 255)
            : TrayMenuColors.Text;
        var bounds = new Rectangle(0, 0, e.Item.Width, e.Item.Height);
        TextRenderer.DrawText(e.Graphics, e.Text, e.Item.Font, bounds, color,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        int y = e.Item.Height / 2;
        var rect = new RectangleF(18, y, Math.Max(0, e.Item.Width - 36), 1);
        using var brush = new LinearGradientBrush(rect, Color.FromArgb(0, TrayMenuColors.Divider), TrayMenuColors.Divider, LinearGradientMode.Horizontal);
        var blend = new ColorBlend(3)
        {
            Colors = new[] { Color.FromArgb(0, TrayMenuColors.Divider), TrayMenuColors.Divider, Color.FromArgb(0, TrayMenuColors.Divider) },
            Positions = new[] { 0f, 0.5f, 1f }
        };
        brush.InterpolationColors = blend;
        e.Graphics.FillRectangle(brush, rect);
    }
}

internal sealed class TrayMenuColorTable : ProfessionalColorTable
{
    public override Color ToolStripDropDownBackground => TrayMenuColors.Bg;
    public override Color MenuBorder => TrayMenuColors.Border;
    public override Color MenuItemBorder => TrayMenuColors.Hover;
    public override Color MenuItemSelected => TrayMenuColors.Hover;
    public override Color ImageMarginGradientBegin => TrayMenuColors.Bg;
    public override Color ImageMarginGradientMiddle => TrayMenuColors.Bg;
    public override Color ImageMarginGradientEnd => TrayMenuColors.Bg;
    public override Color SeparatorDark => TrayMenuColors.Divider;
    public override Color SeparatorLight => TrayMenuColors.Divider;
}

public sealed class TrayHost : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu;
    private Icon _baseIcon;
    private Icon _dynIcon;
    private IntPtr _dynHandle = IntPtr.Zero;
    private DateTime _lastHoverRaise = DateTime.MinValue;
    private string _lastTip = "";

    public event Action Hovered;
    public event Action LeftClicked;
    public event Action OpenRequested;
    public event Action AllAutoRequested;
    public event Action ExitRequested;

    public TrayHost()
    {
        _icon = new NotifyIcon { Text = "HubSMX · 风扇 / 亮度 / 任务栏监控", Visible = false };
        try
        {
            string exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe)) _baseIcon = Icon.ExtractAssociatedIcon(exe);
        }
        catch { }
        _baseIcon ??= SystemIcons.Application;
        _icon.Icon = _baseIcon;

        var menu = new TrayMenu();
        _menu = menu;
        _menu.Padding = new Padding(7);
        _menu.MinimumSize = new Size(210, 0);
        ToolStripMenuItem AddItem(string text, Action onClick, string tag = null)
        {
            var it = new ToolStripMenuItem(text)
            {
                AutoSize = false,
                Width = 196,
                Height = 38,
                Padding = new Padding(0),
                Margin = new Padding(0),
                TextAlign = ContentAlignment.MiddleCenter,
                Tag = tag,
                ForeColor = TrayMenuColors.Text
            };
            it.Click += (_, __) => onClick();
            _menu.Items.Add(it);
            return it;
        }
        AddItem("打开 HubSMX 面板", () => OpenRequested?.Invoke(), "primary");
        AddItem("全部恢复自动", () => AllAutoRequested?.Invoke());
        var sep = new ToolStripSeparator { AutoSize = false, Width = 196, Height = 11, Margin = new Padding(0) };
        _menu.Items.Add(sep);
        AddItem("退出", () => ExitRequested?.Invoke(), "danger");
        _icon.ContextMenuStrip = _menu;

        _icon.MouseMove += (_, __) =>
        {
            var now = DateTime.UtcNow;
            if ((now - _lastHoverRaise).TotalMilliseconds < 120) return;
            _lastHoverRaise = now;
            Hovered?.Invoke();
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) LeftClicked?.Invoke();
        };
        _icon.Visible = true;
    }

    public void SetTooltip(string text)
    {
        try
        {
            if (string.IsNullOrEmpty(text)) return;
            if (text.Length > 62) text = text.Substring(0, 62);
            if (text == _lastTip) return;
            _lastTip = text;
            _icon.Text = text;
        }
        catch { }
    }

    /// <summary>把托盘图标画成当前 CPU 温度数字，按温度变色（蓝/橙/红）。temp 为 null 时还原原始图标。</summary>
    public void SetTempIcon(double? temp, double warnAt = 70, double hotAt = 85)
    {
        try
        {
            if (!temp.HasValue)
            {
                if (_dynIcon != null) { _icon.Icon = _baseIcon; DisposeDyn(); }
                return;
            }
            int v = (int)Math.Round(temp.Value);
            if (_dynIcon != null && _lastTemp == v && _lastHotAt == hotAt && _lastWarnAt == warnAt) return;
            _lastTemp = v; _lastHotAt = hotAt; _lastWarnAt = warnAt;

            Color bg = v >= hotAt ? Color.FromArgb(214, 59, 59)
                : v >= warnAt ? Color.FromArgb(196, 116, 28)
                : Color.FromArgb(45, 111, 214);

            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                using var path = RoundedRect(new RectangleF(1, 1, 30, 30), 7);
                using var brush = new SolidBrush(bg);
                g.FillPath(brush, path);

                string s = v.ToString();
                float size = s.Length >= 3 ? 13 : s.Length == 2 ? 17 : 19;
                using var font = new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel);
                var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                var rect = new RectangleF(0, -1, 32, 33);
                using var tb = new SolidBrush(Color.White);
                g.DrawString(s, font, tb, rect, sf);
            }

            IntPtr h = bmp.GetHicon();
            var newIcon = Icon.FromHandle(h);
            _icon.Icon = newIcon;
            var old = _dynHandle;
            _dynIcon = newIcon;
            _dynHandle = h;
            if (old != IntPtr.Zero) DestroyIcon(old);
        }
        catch
        {
            // 动态图标失败就用原图标
        }
    }

    private int _lastTemp = int.MinValue;
    private double _lastHotAt = -1, _lastWarnAt = -1;

    internal static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    private void DisposeDyn()
    {
        _dynIcon = null;
        if (_dynHandle != IntPtr.Zero)
        {
            DestroyIcon(_dynHandle);
            _dynHandle = IntPtr.Zero;
        }
    }

    public void Balloon(string title, string text)
    {
        try { _icon.ShowBalloonTip(4500, title, text, ToolTipIcon.Info); } catch { }
    }

    public void Dispose()
    {
        try
        {
            _icon.Visible = false;
            _icon.Icon = null;
            _icon.Dispose();
            _menu.Dispose();
            DisposeDyn();
            _baseIcon?.Dispose();
        }
        catch { }
    }
}

/// <summary>判断鼠标是否停在任务栏通知区域（托盘图标区）或溢出的隐藏图标面板里。</summary>
public static class TrayArea
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT pt);

    private static bool In(IntPtr h, POINT pt)
    {
        if (h == IntPtr.Zero || !IsWindowVisible(h)) return false;
        if (!GetWindowRect(h, out var r)) return false;
        return pt.X >= r.Left && pt.X <= r.Right && pt.Y >= r.Top && pt.Y <= r.Bottom;
    }

    public static bool IsCursorOverTray()
    {
        try
        {
            if (!GetCursorPos(out var pt)) return false;
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return false;
            // Win11 右下角托盘图标区/时钟区
            IntPtr notify = FindWindowEx(tray, IntPtr.Zero, "TrayNotifyWnd", null);
            if (In(notify, pt)) return true;
            // “显示隐藏的图标”溢出面板打开时
            IntPtr overflow = FindWindow("NotifyIconOverflowWindow", null);
            if (In(overflow, pt)) return true;
            return false;
        }
        catch { return false; }
    }

    /// <summary>判断鼠标是否停在指定窗口（物理像素坐标）范围内。</summary>
    public static bool IsCursorOverWindow(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return false;
            if (!GetCursorPos(out var pt)) return false;
            return In(hwnd, pt);
        }
        catch { return false; }
    }
}

public static class TrayPromoter
{
    private const string KeyPath = @"Control Panel\NotifyIconSettings";

    public static bool SetPromoted(string exePath, bool promoted)
    {
        try
        {
            if (string.IsNullOrEmpty(exePath)) return false;
            using var root = Registry.CurrentUser.OpenSubKey(KeyPath, true);
            if (root == null) return false;
            bool found = false;
            foreach (var sub in root.GetSubKeyNames())
            {
                using var k = root.OpenSubKey(sub, true);
                if (k == null) continue;
                if (k.GetValue("ExecutablePath") is string path && string.Equals(path, exePath, StringComparison.OrdinalIgnoreCase))
                {
                    k.SetValue("IsPromoted", promoted ? 1 : 0, RegistryValueKind.DWord);
                    found = true;
                }
            }
            return found;
        }
        catch
        {
            return false;
        }
    }
}