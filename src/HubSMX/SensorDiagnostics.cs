using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace HubSMX;

public sealed class ThermalProbeResult
{
    public double? TempC;
    public string Detail = "";
}

/// <summary>ACPI 温区回退：笔记本/部分品牌机在 LHM 读不到 CPU 传感器时可用。</summary>
public static class AcpiThermalReader
{
    private static readonly object Sync = new();
    private static ThermalProbeResult _cache = new() { Detail = "未探测" };
    private static DateTime _cacheAt = DateTime.MinValue;

    public static ThermalProbeResult Probe(bool force)
    {
        lock (Sync)
        {
            if (!force && (DateTime.UtcNow - _cacheAt).TotalSeconds < 4.0) return _cache;
            var result = ReadNow();
            _cache = result;
            _cacheAt = DateTime.UtcNow;
            return result;
        }
    }

    private static ThermalProbeResult ReadNow()
    {
        var res = new ThermalProbeResult();
        try
        {
            var zones = new List<string>();
            double? max = null;
            using var searcher = new ManagementObjectSearcher(
                @"root\WMI", "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            foreach (ManagementObject mo in searcher.Get())
            {
                try
                {
                    object rawObj = mo["CurrentTemperature"];
                    if (rawObj == null) continue;
                    double raw = Convert.ToDouble(rawObj, CultureInfo.InvariantCulture);
                    double c = raw / 10.0 - 273.15;
                    string instance = Convert.ToString(mo["InstanceName"], CultureInfo.InvariantCulture) ?? "";
                    zones.Add($"{instance.Trim()}={c:0.0}℃");
                    if (c > 0 && c < 150 && (!max.HasValue || c > max.Value)) max = c;
                }
                catch { }
                finally
                {
                    try { mo.Dispose(); } catch { }
                }
            }
            res.TempC = max;
            res.Detail = zones.Count == 0
                ? "MSAcpi_ThermalZoneTemperature 未返回温区"
                : string.Join("; ", zones);
        }
        catch (Exception ex)
        {
            res.Detail = $"{ex.GetType().Name}: {ex.Message}";
        }
        return res;
    }
}

public sealed class NvidiaSmiSnapshot
{
    public double? TempC;
    public double? LoadPct;
    public double? PowerW;
    public double? VramUsedMb;
    public double? VramTotalMb;
    public double? ClockMhz;
    public string Detail = "未探测";
}

/// <summary>NVIDIA 驱动 nvidia-smi 回退：LHM/NVAPI 在某些混合输出笔记本上枚举不到独显传感器时尝试。</summary>
public static class NvidiaSmiFallback
{
    private static readonly object Sync = new();
    private static NvidiaSmiSnapshot _cache = new() { Detail = "未探测" };
    private static DateTime _cacheAt = DateTime.MinValue;

    public static NvidiaSmiSnapshot Query(bool force)
    {
        lock (Sync)
        {
            if (!force && (DateTime.UtcNow - _cacheAt).TotalSeconds < 3.0) return _cache;
            var result = ReadNow();
            _cache = result;
            _cacheAt = DateTime.UtcNow;
            return result;
        }
    }

    public static ThermalProbeResult Probe(bool force)
    {
        var q = Query(force);
        return new ThermalProbeResult { TempC = q.TempC, Detail = q.Detail };
    }

    private static double? ParseField(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string t = text.Trim();
        if (t.StartsWith("[", StringComparison.Ordinal)) return null;
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : null;
    }

    private static NvidiaSmiSnapshot ReadNow()
    {
        var res = new NvidiaSmiSnapshot();
        try
        {
            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe");
            if (!File.Exists(exe)) exe = "nvidia-smi";
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "--query-gpu=temperature.gpu,utilization.gpu,power.draw,memory.used,memory.total,clocks.current.graphics --format=csv,noheader,nounits",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null)
            {
                res.Detail = "无法启动 nvidia-smi";
                return res;
            }
            if (!p.WaitForExit(2000))
            {
                try { p.Kill(true); } catch { try { p.Kill(); } catch { } }
                res.Detail = "nvidia-smi 执行超时";
                return res;
            }
            string output = p.StandardOutput.ReadToEnd();
            string err = p.StandardError.ReadToEnd();
            if (p.ExitCode != 0)
            {
                res.Detail = $"退出码 {p.ExitCode}: {err.Trim()}";
                return res;
            }
            bool parsedAny = false;
            foreach (var rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;
                string[] cols = line.Split(',');
                if (cols.Length < 6) continue;
                double? temp = ParseField(cols[0]);
                double? load = ParseField(cols[1]);
                double? power = ParseField(cols[2]);
                double? used = ParseField(cols[3]);
                double? total = ParseField(cols[4]);
                double? clock = ParseField(cols[5]);
                if (temp.HasValue && (temp.Value <= 0 || temp.Value >= 150)) temp = null;
                if (load.HasValue) load = Math.Clamp(load.Value, 0, 100);
                if (power.HasValue && (power.Value < 0 || power.Value > 2000)) power = null;
                if (used.HasValue && used.Value < 0) used = null;
                if (total.HasValue && total.Value <= 0) total = null;
                if (clock.HasValue && (clock.Value <= 0 || clock.Value > 10000)) clock = null;
                res.TempC = temp;
                res.LoadPct = load;
                res.PowerW = power;
                res.VramUsedMb = used;
                res.VramTotalMb = total;
                res.ClockMhz = clock;
                parsedAny = temp.HasValue || load.HasValue || power.HasValue || used.HasValue || clock.HasValue;
                if (parsedAny) break;
            }
            if (!parsedAny)
            {
                res.Detail = "无有效输出";
                return res;
            }
            var parts = new List<string>();
            if (res.TempC.HasValue) parts.Add($"温度 {res.TempC.Value:0.0}℃");
            if (res.LoadPct.HasValue) parts.Add($"占用 {res.LoadPct.Value:0}%");
            if (res.PowerW.HasValue) parts.Add($"功耗 {res.PowerW.Value:0.0}W");
            if (res.VramUsedMb.HasValue && res.VramTotalMb.HasValue) parts.Add($"显存 {res.VramUsedMb.Value:0}/{res.VramTotalMb.Value:0}MB");
            if (res.ClockMhz.HasValue) parts.Add($"频率 {res.ClockMhz.Value:0}MHz");
            res.Detail = parts.Count > 0 ? "GPU " + string.Join(" · ", parts) : "无有效输出";
        }
        catch (Exception ex)
        {
            res.Detail = $"{ex.GetType().Name}: {ex.Message}";
        }
        return res;
    }
}

/// <summary>一键生成传感器诊断报告，保存到桌面并脱敏；供用户发给开发者定位笔记本读不到温度的问题。</summary>
public static class SensorDiagnostics
{
    private static readonly UTF8Encoding Utf8Bom = new(true);

    public static string Generate(FanService svc, AppConfig cfg, out string error)
    {
        error = "";
        try
        {
            string report = BuildReport(svc, cfg);
            string dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrEmpty(dir)) dir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrEmpty(dir)) dir = Path.GetTempPath();
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"HubSMX-诊断报告-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(path, report, Utf8Bom);
            return path;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    public static string BuildReport(FanService svc, AppConfig cfg)
    {
        var sb = new StringBuilder();
        var now = DateTime.Now;
        sb.AppendLine("HubSMX 传感器诊断报告");
        sb.AppendLine($"生成时间: {now:yyyy-MM-dd HH:mm:ss} ({TimeZoneInfo.Local.DisplayName})");
        sb.AppendLine();

        sb.AppendLine("== 软件与系统环境 ==");
        try
        {
            var asm = typeof(SensorDiagnostics).Assembly;
            string loc = asm.Location ?? "";
            string fileVer = "";
            try { if (loc.Length > 0) fileVer = FileVersionInfo.GetVersionInfo(loc).FileVersion ?? ""; } catch { }
            sb.AppendLine($"HubSMX 版本: {asm.GetName().Version} | FileVersion: {fileVer}");
        }
        catch (Exception ex) { sb.AppendLine("HubSMX 版本读取失败: " + ex.Message); }
        sb.AppendLine($"OS: {RuntimeInformation.OSDescription} | ProcessArch: {RuntimeInformation.ProcessArchitecture} | OSArch: {RuntimeInformation.OSArchitecture}");
        sb.AppendLine($"Windows 版本: {WindowsVersionText()}");
        sb.AppendLine($"管理员权限: {IsAdministrator()}");
        sb.AppendLine($".NET: {RuntimeInformation.FrameworkDescription}");
        try
        {
            var lhmAsm = typeof(LibreHardwareMonitor.Hardware.Computer).Assembly;
            sb.AppendLine($"LibreHardwareMonitorLib: {lhmAsm.GetName().Version}");
        }
        catch { }
        sb.AppendLine($"CPU: {svc?.CpuName} | GPU: {svc?.GpuName} | 硬件摘要: {svc?.HwSummary}");
        sb.AppendLine();

        sb.AppendLine("== 相关设置 ==");
        if (cfg != null)
        {
            sb.AppendLine($"CpuTempSource={cfg.CpuTempSource} | GpuTempSource={cfg.GpuTempSource}");
            sb.AppendLine($"PollMs={cfg.PollMs} | ShowTempCard={cfg.ShowTempCard} | ShowTaskbarStrip={cfg.ShowTaskbarStrip} | ShowChartCard={cfg.ShowChartCard}");
            sb.AppendLine($"GlobalControl={cfg.GlobalControl} | HiddenCards=[{string.Join(",", cfg.HiddenCards ?? new List<string>())}]");
        }
        sb.AppendLine();

        sb.AppendLine("== 系统硬件信息（WMI） ==");
        sb.AppendLine("[Win32_ComputerSystem]");
        sb.Append(WmiRows("Win32_ComputerSystem", "Manufacturer", "Model", "SystemFamily", "SystemType", "TotalPhysicalMemory"));
        sb.AppendLine("[Win32_BIOS]");
        sb.Append(WmiRows("Win32_BIOS", "Manufacturer", "SMBIOSBIOSVersion", "ReleaseDate"));
        sb.AppendLine("[Win32_Processor]");
        sb.Append(WmiRows("Win32_Processor", "Name", "NumberOfCores", "NumberOfLogicalProcessors", "MaxClockSpeed"));
        sb.AppendLine("[Win32_VideoController]");
        sb.Append(WmiRows("Win32_VideoController", "Name", "AdapterCompatibility", "DriverVersion", "Status", "ConfigManagerErrorCode", "PNPDeviceID"));
        sb.AppendLine();

        sb.AppendLine("== 相关驱动/组件文件（常见路径检查，仅供参考） ==");
        CheckFile(sb, Path.Combine(Environment.SystemDirectory, "nvml.dll"));
        CheckFile(sb, Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"));
        CheckFile(sb, Path.Combine(Environment.SystemDirectory, "drivers", "WinRing0x64.sys"));
        CheckFile(sb, Path.Combine(Environment.SystemDirectory, "drivers", "PawnIO.sys"));
        sb.AppendLine();

        sb.AppendLine("== LibreHardwareMonitor 与回退探测 ==");
        try
        {
            sb.Append(svc?.BuildHardwareTreeDump() ?? "(无硬件树)");
        }
        catch (Exception ex)
        {
            sb.AppendLine("生成硬件树异常: " + ex);
        }
        sb.AppendLine();

        sb.AppendLine("== 最近错误日志 ==");
        try
        {
            string logPath = LogUtil.ErrorLogPath;
            if (File.Exists(logPath))
            {
                string text = File.ReadAllText(logPath);
                const int max = 12000;
                if (text.Length > max) text = "...(仅保留末尾)..." + Environment.NewLine + text[^max..];
                sb.Append(Sanitize(text));
            }
            else
            {
                sb.AppendLine("(无 error.log)");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine("读取日志失败: " + ex.Message);
        }

        return Sanitize(sb.ToString());
    }

    private static string WindowsVersionText()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key != null)
            {
                object prod = key.GetValue("ProductName");
                object disp = key.GetValue("DisplayVersion");
                object build = key.GetValue("CurrentBuild");
                object ubr = key.GetValue("UBR");
                return $"{prod} {disp} Build {build}.{ubr}";
            }
        }
        catch { }
        return Environment.OSVersion.VersionString;
    }

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static string WmiRows(string cls, params string[] props)
    {
        var sb = new StringBuilder();
        try
        {
            string query = "SELECT " + string.Join(",", props) + " FROM " + cls;
            using var searcher = new ManagementObjectSearcher(query);
            int count = 0;
            foreach (ManagementObject mo in searcher.Get())
            {
                count++;
                var pairs = new List<string>();
                foreach (var prop in props)
                {
                    object v = null;
                    try { v = mo[prop]; } catch { }
                    pairs.Add($"{prop}={v ?? "(null)"}");
                }
                sb.AppendLine("  - " + string.Join(" | ", pairs));
            }
            if (count == 0) sb.AppendLine("  (无记录)");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"  (WMI {cls} 读取失败: {ex.GetType().Name}: {ex.Message})");
        }
        return sb.ToString();
    }

    private static void CheckFile(StringBuilder sb, string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                sb.AppendLine($"  {path}: 不存在");
                return;
            }
            string ver = FileVersionInfo.GetVersionInfo(path).FileVersion ?? "";
            long len = new FileInfo(path).Length;
            sb.AppendLine($"  {path}: 存在 | 版本={ver} | 大小={len}");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"  {path}: 检查失败 {ex.Message}");
        }
    }

    private static string Sanitize(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        try
        {
            string user = Environment.UserName;
            if (!string.IsNullOrEmpty(user))
            {
                text = Regex.Replace(text, @"C:\\Users\\" + Regex.Escape(user) + @"(?=\\|\\|\s|$|""|')",
                    @"C:\Users\<USER>", RegexOptions.IgnoreCase);
                text = Regex.Replace(text, Regex.Escape(user), "<USER>", RegexOptions.IgnoreCase);
            }
            text = Regex.Replace(text, @"C:\\Users\\[^\\\r\n""']+", @"C:\Users\<USER>", RegexOptions.IgnoreCase);
        }
        catch { }
        return text;
    }
}
