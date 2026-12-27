using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace HubSMX;

/// <summary>一块可调亮度的显示器（主要通过 DDC/CI 高阶层接口读写）。</summary>
public sealed class BrightnessMonitor
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "显示器";
    public string DeviceName { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public bool IsPrimary { get; set; }
    public IntPtr Handle { get; set; }
    public uint Min { get; set; }
    public uint Max { get; set; }
    public int Value { get; set; }
    public bool CanSet { get; set; } = true;

    public int Percent
    {
        get
        {
            uint span = Max > Min ? Max - Min : 100;
            return (int)Math.Round(Math.Clamp((Value - (double)Min) / span, 0, 1) * 100);
        }
    }

    public int ValueFromPercent(double pct)
    {
        uint span = Max > Min ? Max - Min : 100;
        double v = Min + span * Math.Clamp(pct / 100.0, 0, 1);
        return (int)Math.Round(v);
    }
}

/// <summary>
/// 屏幕亮度控制：用 dxva2 的 Monitor Configuration API（DDC/CI）枚举物理显示器并读写亮度。
/// 类似 Twinkle Tray 的核心能力，支持多屏枚举；显示器不支持或休眠时不抛异常，交给界面降级显示。
/// </summary>
public sealed class BrightnessService : IDisposable
{
    private readonly List<BrightnessMonitor> _monitors = new();
    private bool _disposed;

    public IReadOnlyList<BrightnessMonitor> Monitors => _monitors;

    public BrightnessService()
    {
        Refresh();
    }

    public bool Refresh()
    {
        if (_disposed) return false;
        ReleaseHandles();
        _monitors.Clear();

        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref RECT rect, IntPtr data) =>
            {
                var mi = new MONITORINFOEX();
                mi.cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));
                if (!GetMonitorInfo(hMon, ref mi)) return true;
                string device = mi.szDevice ?? "";
                bool primary = (mi.dwFlags & 1) != 0;

                uint count = 0;
                if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out count) || count == 0) return true;
                if (count > 16) count = 16;
                var arr = new PHYSICAL_MONITOR[count];
                if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, arr)) return true;

                int indexInMonitor = 0;
                foreach (var pm in arr)
                {
                    uint min = 0, cur = 0, max = 0;
                    bool ok = GetMonitorBrightness(pm.hPhysicalMonitor, out min, out cur, out max);
                    bool valid = ok && max > min;
                    var mon = new BrightnessMonitor
                    {
                        Id = $"{device}#{indexInMonitor}",
                        DeviceName = device,
                        Width = rect.Right - rect.Left,
                        Height = rect.Bottom - rect.Top,
                        IsPrimary = primary && indexInMonitor == 0,
                        Handle = pm.hPhysicalMonitor,
                        Min = valid ? min : 0,
                        Max = valid ? max : 100,
                        Value = valid ? (int)Math.Clamp(cur, min, max) : 0,
                        CanSet = valid
                    };
                    _monitors.Add(mon);
                    indexInMonitor++;

                    if (!valid)
                    {
                        // 不支持的物理显示器也保留占位，但释放句柄避免泄漏
                        DestroyPhysicalMonitor(pm.hPhysicalMonitor);
                        mon.Handle = IntPtr.Zero;
                    }
                }
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // 枚举失败时保留空列表
        }

        // 命名：主屏 / 显示器 N；标注分辨率便于多屏区分
        int n = 0;
        foreach (var m in _monitors)
        {
            n++;
            string prefix = m.IsPrimary ? $"主屏" : $"显示器 {n}";
            m.Label = m.Width > 0 && m.Height > 0 ? $"{prefix} · {m.Width}×{m.Height}" : prefix;
        }
        return _monitors.Count > 0;
    }

    /// <summary>重新从硬件读取指定显示器的当前亮度。</summary>
    public bool ReadCurrent(BrightnessMonitor mon)
    {
        if (_disposed || mon == null || mon.Handle == IntPtr.Zero) return false;
        try
        {
            uint min, cur, max;
            if (!GetMonitorBrightness(mon.Handle, out min, out cur, out max)) return false;
            if (max <= min) return false;
            mon.Min = min;
            mon.Max = max;
            mon.Value = (int)Math.Clamp(cur, min, max);
            mon.CanSet = true;
            return true;
        }
        catch { return false; }
    }

    /// <summary>按百分比设置亮度（0-100），返回是否成功。</summary>
    public bool SetPercent(BrightnessMonitor mon, double percent)
    {
        if (_disposed || mon == null || mon.Handle == IntPtr.Zero || !mon.CanSet) return false;
        try
        {
            int target = mon.ValueFromPercent(percent);
            target = (int)Math.Clamp(target, (int)mon.Min, (int)mon.Max);
            if (!SetMonitorBrightness(mon.Handle, (uint)target)) return false;
            mon.Value = target;
            return true;
        }
        catch { return false; }
    }

    private void ReleaseHandles()
    {
        foreach (var m in _monitors)
        {
            try
            {
                if (m.Handle != IntPtr.Zero)
                {
                    DestroyPhysicalMonitor(m.Handle);
                    m.Handle = IntPtr.Zero;
                }
            }
            catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseHandles();
        _monitors.Clear();
    }

    // ---------- Win32 ----------
    private delegate bool MonitorEnumProc(IntPtr hMon, IntPtr hdc, ref RECT rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc cb, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX info);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint count);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint count, [Out] PHYSICAL_MONITOR[] arr);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint min, out uint cur, out uint max);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint value);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitor(IntPtr hMonitor);
}