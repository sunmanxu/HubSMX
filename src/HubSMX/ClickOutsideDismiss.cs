using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace HubSMX;

/// <summary>
/// 弹出气泡/右键菜单打开期间安装一个低级鼠标钩子：点击弹出层以外的任何位置时自动收起。
/// 无激活窗口（WS_EX_NOACTIVATE）或独立 Popup 上的菜单不会像普通窗口那样因失活自动关闭，需要这个兜底。
/// </summary>
internal sealed class ClickOutsideDismiss : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_XBUTTONDOWN = 0x020B;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    private readonly HookProc _proc;
    private readonly Func<IntPtr> _hwndProvider;
    private readonly Action _dismiss;
    private readonly bool _anyClick;
    private IntPtr _hook;
    private bool _dismissed;

    /// <param name="hwndProvider">弹出层窗口句柄；点击落在该窗口矩形内不收起。</param>
    /// <param name="dismiss">收起回调。</param>
    /// <param name="anyClick">为 true 时任意鼠标按下（包括落在弹出层上）都收起，适合可穿透的提示气泡。</param>
    public ClickOutsideDismiss(Func<IntPtr> hwndProvider, Action dismiss, bool anyClick = false)
    {
        _hwndProvider = hwndProvider;
        _dismiss = dismiss;
        _anyClick = anyClick;
        _proc = HookCallback;
        try { _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandle(null), 0); }
        catch { _hook = IntPtr.Zero; }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_dismissed)
        {
            int msg = wParam.ToInt32();
            if (msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN || msg == WM_MBUTTONDOWN || msg == WM_XBUTTONDOWN)
            {
                bool outside = _anyClick;
                if (!outside)
                {
                    var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    IntPtr h = IntPtr.Zero;
                    try { h = _hwndProvider != null ? _hwndProvider() : IntPtr.Zero; } catch { }
                    if (h == IntPtr.Zero || !GetWindowRect(h, out RECT rc)) outside = true;
                    else
                    {
                        outside = info.pt.X < rc.Left || info.pt.X >= rc.Right
                               || info.pt.Y < rc.Top || info.pt.Y >= rc.Bottom;
                    }
                }
                if (outside)
                {
                    _dismissed = true;
                    var d = _dismiss;
                    var disp = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
                    disp.BeginInvoke(new Action(() => { try { d(); } catch { } }), DispatcherPriority.Send);
                }
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        _dismissed = true;
        if (_hook != IntPtr.Zero)
        {
            try { UnhookWindowsHookEx(_hook); } catch { }
            _hook = IntPtr.Zero;
        }
    }
}
