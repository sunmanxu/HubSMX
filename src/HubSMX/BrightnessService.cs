using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace HubSMX;

/// <summary>一块可调亮度的显示器（主要通过 DDC/CI 高阶层接口读写）。</summary>
public sealed class BrightnessMonitor
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "显示器";
    public string Model { get; set; } = "";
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
                    string model = ReadMonitorModel(device, indexInMonitor);
                    if (string.IsNullOrEmpty(model))
                        model = CleanModel(pm.szPhysicalMonitorDescription);
                    var mon = new BrightnessMonitor
                    {
                        Id = $"{device}#{indexInMonitor}",
                        DeviceName = device,
                        Model = model ?? "",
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

        // 命名：主屏/显示器 N · 型号 · 分辨率；型号读不到时退回原样式
        int n = 0;
        var modelCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in _monitors)
        {
            if (string.IsNullOrEmpty(m.Model)) continue;
            modelCounts.TryGetValue(m.Model, out int c);
            modelCounts[m.Model] = c + 1;
        }
        foreach (var m in _monitors)
        {
            n++;
            string prefix = m.IsPrimary ? $"主屏" : $"显示器 {n}";
            string name = m.Model;
            if (!string.IsNullOrEmpty(name) && modelCounts.TryGetValue(name, out int mc) && mc > 1)
                name = $"{name} {n}";
            string res = m.Width > 0 && m.Height > 0 ? $"{m.Width}×{m.Height}" : "";
            if (!string.IsNullOrEmpty(name) && res.Length > 0) m.Label = $"{prefix} · {name} · {res}";
            else if (!string.IsNullOrEmpty(name)) m.Label = $"{prefix} · {name}";
            else m.Label = res.Length > 0 ? $"{prefix} · {res}" : prefix;
        }
        return _monitors.Count > 0;
    }

    /// <summary>通过 EnumDisplayDevices + 显示器枚举注册表项读取型号名（如 Mi Monitor / Sculptor / S2719DGF）。</summary>
    private static string ReadMonitorModel(string deviceName, int index)
    {
        try
        {
            var models = new List<string>();
            for (uint i = 0; i < 8; i++)
            {
                var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE)) };
                if (!EnumDisplayDevices(deviceName, i, ref dd, 1)) break;
                string model = "";
                try
                {
                    string id = dd.DeviceID ?? "";
                    var parts = id.Split('#');
                    if (parts.Length >= 3)
                    {
                        string sub = $@"SYSTEM\CurrentControlSet\Enum\DISPLAY\{parts[1]}\{parts[2]}";
                        using var key = Registry.LocalMachine.OpenSubKey(sub);
                        if (key != null)
                        {
                            model = CleanModel(key.GetValue("FriendlyName") as string);
                            if (string.IsNullOrEmpty(model))
                                model = CleanModel(key.GetValue("DeviceDesc") as string);
                        }
                    }
                }
                catch { }
                models.Add(model ?? "");
            }
            if (index >= 0 && index < models.Count && !string.IsNullOrEmpty(models[index])) return models[index];
            foreach (var m in models) if (!string.IsNullOrEmpty(m)) return m;
        }
        catch { }
        return "";
    }

    /// <summary>从 Windows 显示器 FriendlyName（如 "...;Generic Monitor (%1);(Sculptor)"）中取出括号里的实际型号。</summary>
    private static string CleanModel(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        int semi = s.LastIndexOf(';');
        if (semi >= 0) s = s[(semi + 1)..].Trim();
        int lp = s.LastIndexOf('('), rp = s.LastIndexOf(')');
        if (lp >= 0 && rp > lp + 1) s = s.Substring(lp + 1, rp - lp - 1).Trim();
        if (s.Length == 0) return "";
        if (s.Contains("Generic", StringComparison.OrdinalIgnoreCase)) return "";
        return s;
    }

    /// <summary>重新从硬件读取指定显示器的当前亮度；若初始枚举失败（休眠/DDC 暂不可用），自动重新枚举并恢复可调状态。</summary>
    public bool ReadCurrent(BrightnessMonitor mon)
    {
        if (_disposed || mon == null) return false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (mon.Handle == IntPtr.Zero || !mon.CanSet)
            {
                // 启动/唤醒初期 DDC 偶发读取失败，界面曾被标记为不支持；这里重新枚举找回句柄
                if (!RecoverMonitor(mon)) continue;
            }
            else if (attempt > 0)
            {
                if (!RecoverMonitor(mon)) return false;
                System.Threading.Thread.Sleep(15);
            }
            if (mon.Handle == IntPtr.Zero) continue;
            try
            {
                uint min, cur, max;
                if (!GetMonitorBrightness(mon.Handle, out min, out cur, out max)) continue;
                if (max <= min) return false;
                mon.Min = min;
                mon.Max = max;
                mon.Value = (int)Math.Clamp(cur, min, max);
                mon.CanSet = true;
                return true;
            }
            catch { }
        }
        return false;
    }

    /// <summary>按百分比设置亮度（0-100），返回是否成功；句柄失效（显示器休眠/唤醒/DDC 重置）时自动重新枚举并重试一次。</summary>
    public bool SetPercent(BrightnessMonitor mon, double percent)
    {
        if (_disposed || mon == null) return false;
        if (mon.Handle == IntPtr.Zero || !mon.CanSet)
        {
            if (!RecoverMonitor(mon)) return false;
        }
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0)
            {
                if (!RecoverMonitor(mon)) return false;
                System.Threading.Thread.Sleep(15);
            }
            if (mon.Handle == IntPtr.Zero || !mon.CanSet) continue;
            try
            {
                int target = mon.ValueFromPercent(percent);
                target = (int)Math.Clamp(target, (int)mon.Min, (int)mon.Max);
                if (!SetMonitorBrightness(mon.Handle, (uint)target)) continue;
                mon.Value = target;
                return true;
            }
            catch { }
        }
        return false;
    }

    /// <summary>重新枚举物理显示器，找到同一块显示器并替换失效句柄，保留 BrightnessMonitor 对象引用不变。</summary>
    private bool RecoverMonitor(BrightnessMonitor mon)
    {
        if (_disposed || mon == null || string.IsNullOrEmpty(mon.Id)) return false;
        IntPtr newHandle = IntPtr.Zero;
        uint foundMin = 0, foundCur = 0, foundMax = 0;
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref RECT rect, IntPtr data) =>
            {
                var mi = new MONITORINFOEX();
                mi.cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));
                if (!GetMonitorInfo(hMon, ref mi)) return true;
                string device = mi.szDevice ?? "";

                uint count = 0;
                if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out count) || count == 0) return true;
                if (count > 16) count = 16;
                var arr = new PHYSICAL_MONITOR[count];
                if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, arr)) return true;

                bool hit = false;
                for (int i = 0; i < count; i++)
                {
                    string id = $"{device}#{i}";
                    if (!hit && id == mon.Id)
                    {
                        uint mn, cur, mx;
                        if (GetMonitorBrightness(arr[i].hPhysicalMonitor, out mn, out cur, out mx) && mx > mn)
                        {
                            newHandle = arr[i].hPhysicalMonitor;
                            foundMin = mn; foundCur = cur; foundMax = mx;
                            hit = true;
                        }
                        else
                        {
                            try { DestroyPhysicalMonitor(arr[i].hPhysicalMonitor); } catch { }
                        }
                    }
                    else
                    {
                        try { DestroyPhysicalMonitor(arr[i].hPhysicalMonitor); } catch { }
                    }
                }
                return !hit;
            }, IntPtr.Zero);
        }
        catch { }

        if (newHandle == IntPtr.Zero) return false;
        if (mon.Handle != IntPtr.Zero && mon.Handle != newHandle)
        {
            try { DestroyPhysicalMonitor(mon.Handle); } catch { }
        }
        mon.Handle = newHandle;
        mon.Min = foundMin;
        mon.Max = foundMax;
        mon.Value = (int)Math.Clamp(foundCur, foundMin, foundMax);
        mon.CanSet = foundMax > foundMin;
        return mon.CanSet;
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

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