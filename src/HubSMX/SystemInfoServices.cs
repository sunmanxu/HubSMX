using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Microsoft.Win32;

namespace HubSMX;

public sealed class HardwareDetailInfo
{
    public string Cpu = "—";
    public string Gpu = "—";
    public string Motherboard = "—";
    public string Bios = "—";
    public string Os = "—";
    public string Memory = "—";
    public string Uptime = "—";
}

/// <summary>硬件信息总览卡片使用：CPU / GPU / 主板 / BIOS / 系统 / 内存 / 运行时长。</summary>
public static class HardwareDetailService
{
    private static HardwareDetailInfo _cached;
    private static DateTime _cachedAt = DateTime.MinValue;
    private static string _cachedKey = "";

    private static string Reg(string subKey, string name)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(subKey);
            return k?.GetValue(name)?.ToString()?.Trim() ?? "";
        }
        catch { return ""; }
    }

    private static string PreferCpuName(string registryName, string svcName)
    {
        string r = (registryName ?? "").Trim();
        if (!string.IsNullOrEmpty(r) && !r.Equals("Genuine Intel 0000", StringComparison.OrdinalIgnoreCase)
            && !r.Equals("Genuine Intel(R) 0000", StringComparison.OrdinalIgnoreCase))
            return r;
        return string.IsNullOrWhiteSpace(svcName) ? "—" : svcName;
    }

    public static HardwareDetailInfo Get(FanService svc)
    {
        string gpus = "";
        string cpuSvc = "", mbSvc = "", mem = "";
        try
        {
            if (svc != null)
            {
                cpuSvc = svc.CpuName ?? "";
                mbSvc = svc.MotherboardName ?? "";
                gpus = string.Join(" / ", svc.GetGpuNames());
                var s = svc.Latest;
                if (s?.MemTotalGB.HasValue == true && s.MemTotalGB.Value > 0)
                    mem = $"{s.MemTotalGB.Value:0.0} GB";
            }
        }
        catch { }
        string key = cpuSvc + "|" + gpus + "|" + mbSvc + "|" + mem;
        if (_cached != null && key == _cachedKey && (DateTime.UtcNow - _cachedAt).TotalSeconds < 15)
        {
            _cached.Uptime = FormatUptime();
            return _cached;
        }

        string cpuReg = Reg(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString");
        string boardVendor = Reg(@"HARDWARE\DESCRIPTION\System\BIOS", "BaseBoardManufacturer");
        string boardProduct = Reg(@"HARDWARE\DESCRIPTION\System\BIOS", "BaseBoardProduct");
        string board = (boardVendor + " " + boardProduct).Trim();
        if (string.IsNullOrWhiteSpace(board)) board = mbSvc;
        string biosVendor = Reg(@"HARDWARE\DESCRIPTION\System\BIOS", "BIOSVendor");
        string biosVer = Reg(@"HARDWARE\DESCRIPTION\System\BIOS", "BIOSVersion");
        string bios = (biosVendor + " " + biosVer).Trim();
        string osProduct = Reg(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "ProductName");
        string osDisplay = Reg(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion");
        string osBuild = Reg(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber");
        if (string.IsNullOrWhiteSpace(osBuild)) osBuild = Reg(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuild");
        string os = osProduct;
        try
        {
            var ver = Environment.OSVersion.Version;
            if (ver.Major >= 10 && ver.Build >= 22000)
                os = "Windows 11" + (osProduct.IndexOf("Pro", StringComparison.OrdinalIgnoreCase) >= 0 ? " Pro" : "");
        }
        catch { }
        if (!string.IsNullOrWhiteSpace(osDisplay)) os += " " + osDisplay;
        if (!string.IsNullOrWhiteSpace(osBuild)) os += " (Build " + osBuild + ")";

        _cached = new HardwareDetailInfo
        {
            Cpu = PreferCpuName(cpuReg, cpuSvc),
            Gpu = string.IsNullOrWhiteSpace(gpus) ? "—" : gpus,
            Motherboard = string.IsNullOrWhiteSpace(board) ? "—" : board,
            Bios = string.IsNullOrWhiteSpace(bios) ? "—" : bios,
            Os = string.IsNullOrWhiteSpace(os) ? "—" : os.Trim(),
            Memory = string.IsNullOrWhiteSpace(mem) ? "—" : mem,
            Uptime = FormatUptime()
        };
        _cachedKey = key;
        _cachedAt = DateTime.UtcNow;
        return _cached;
    }

    private static string FormatUptime()
    {
        try
        {
            var ts = TimeSpan.FromMilliseconds(Environment.TickCount64);
            if (ts.TotalDays >= 1) return $"{(int)ts.TotalDays}天 {ts.Hours}小时 {ts.Minutes}分";
            if (ts.TotalHours >= 1) return $"{ts.Hours}小时 {ts.Minutes}分";
            return $"{Math.Max(1, ts.Minutes)}分";
        }
        catch { return "—"; }
    }
}

public sealed class NetworkDetailInfo
{
    public string ConnectionType = "未连接";
    public string AdapterName = "—";
    public string AdapterDescription = "";
    public string Ssid = "";
    public string Signal = "";
    public string LinkSpeed = "—";
    public string IPv4 = "—";
    public string Gateway = "—";
    public string TotalSent = "—";
    public string TotalReceived = "—";
}

/// <summary>网络详情卡片使用：当前活动网卡、Wi-Fi SSID/信号、协商速率、IP/网关和累计流量。</summary>
public static class NetworkDetailService
{
    private static NetworkDetailInfo _cached;
    private static DateTime _cachedAt = DateTime.MinValue;
    private static string _wifiSsid = "";
    private static string _wifiSignal = "";
    private static DateTime _wifiAt = DateTime.MinValue;

    private static string FormatBytes(ulong bytes)
    {
        double v = bytes;
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{v:0} {units[i]}" : $"{v:0.0} {units[i]}";
    }

    private static string FormatRate(long bps)
    {
        if (bps <= 0) return "未知";
        if (bps >= 1_000_000_000) return $"{bps / 1_000_000_000.0:0.#} Gbps";
        if (bps >= 1_000_000) return $"{bps / 1_000_000.0:0.#} Mbps";
        return $"{bps / 1000.0:0.#} Kbps";
    }

    private static void RefreshWifiInfo()
    {
        if ((DateTime.UtcNow - _wifiAt).TotalSeconds < 8) return;
        _wifiAt = DateTime.UtcNow;
        try
        {
            var psi = new ProcessStartInfo("netsh.exe", "wlan show interfaces")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            using var p = Process.Start(psi);
            if (p == null) return;
            string output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(1500))
            {
                try { p.Kill(); } catch { }
                return;
            }
            string ssid = "", signal = "";
            foreach (var raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                int idx = line.IndexOf(':');
                if (idx <= 0) continue;
                string k = line.Substring(0, idx).Trim();
                string v = line.Substring(idx + 1).Trim();
                if (k.Equals("SSID", StringComparison.OrdinalIgnoreCase) && ssid.Length == 0) ssid = v;
                else if ((k == "信号" || k.Equals("Signal", StringComparison.OrdinalIgnoreCase)) && signal.Length == 0) signal = v;
                else if (signal.Length == 0 && v.EndsWith("%") && v.Length <= 5 && int.TryParse(v.TrimEnd('%'), out _))
                    signal = v; // 不同语言版 Windows 的“信号”字段名不同，退化为识别百分比值
            }
            _wifiSsid = ssid;
            _wifiSignal = signal;
        }
        catch { }
    }

    public static NetworkDetailInfo Get()
    {
        if (_cached != null && (DateTime.UtcNow - _cachedAt).TotalSeconds < 1.5) return _cached;
        var info = new NetworkDetailInfo();
        try
        {
            NetworkInterface best = null;
            IPInterfaceProperties bestProps = null;
            int bestScore = int.MinValue;
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                IPInterfaceProperties props = null;
                try { props = ni.GetIPProperties(); } catch { }
                if (props == null) continue;
                string ipv4 = null;
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string a = ua.Address.ToString();
                    if (a.StartsWith("169.254.")) continue;
                    ipv4 = a;
                    break;
                }
                string gw = "";
                try { gw = props.GatewayAddresses.FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString() ?? ""; } catch { }
                if (ipv4 == null) continue;
                int score = (gw.Length > 0 ? 100 : 0) + (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 20 : 10);
                try { score += (int)Math.Min(30, ni.Speed / 1_000_000_000); } catch { }
                if (score > bestScore) { bestScore = score; best = ni; bestProps = props; }
            }
            if (best != null && bestProps != null)
            {
                bool wifi = best.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                info.ConnectionType = wifi ? "Wi-Fi" : best.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? "有线网络" : best.NetworkInterfaceType.ToString();
                info.AdapterName = best.Name;
                info.AdapterDescription = best.Description;
                try { info.LinkSpeed = FormatRate(best.Speed); } catch { }
                try
                {
                    foreach (var ua in bestProps.UnicastAddresses)
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !ua.Address.ToString().StartsWith("169.254."))
                        { info.IPv4 = ua.Address.ToString(); break; }
                }
                catch { }
                try { info.Gateway = bestProps.GatewayAddresses.FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString() ?? "—"; } catch { }
                try
                {
                    var st = best.GetIPv4Statistics();
                    info.TotalSent = FormatBytes((ulong)Math.Max(0, st.BytesSent));
                    info.TotalReceived = FormatBytes((ulong)Math.Max(0, st.BytesReceived));
                }
                catch { }
                if (wifi)
                {
                    RefreshWifiInfo();
                    info.Ssid = _wifiSsid;
                    info.Signal = _wifiSignal;
                }
            }
        }
        catch { }
        _cached = info;
        _cachedAt = DateTime.UtcNow;
        return info;
    }
}
