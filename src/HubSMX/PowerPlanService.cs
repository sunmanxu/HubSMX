using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace HubSMX;

/// <summary>Windows 电源方案快捷切换：极低功耗（自定义 CPU 上限方案）/ 还原平衡 / 卓越性能。</summary>
public static class PowerPlanService
{
    public static readonly Guid BalancedGuid = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    public static readonly Guid EnergySaverGuid = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    public static readonly Guid UltimateGuid = new("e9a42b02-d5df-448d-aa00-03f14749eb61");

    private static readonly Regex GuidRx = new(
        "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        RegexOptions.Compiled);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerGetActiveScheme(IntPtr UserRootPowerKey, out IntPtr ActivePolicyGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSetActiveScheme(IntPtr UserRootPowerKey, ref Guid SchemeGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerEnumerate(IntPtr RootPowerKey, IntPtr SchemeGuid, IntPtr SubGroupOfPowerSettingsGuid,
        uint AccessFlags, uint Index, byte[] Buffer, ref uint BufferSize);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadFriendlyName(IntPtr RootPowerKey, ref Guid SchemeGuid,
        IntPtr SubGroupOfPowerSettingsGuid, IntPtr PowerSettingGuid, byte[] Buffer, ref uint BufferSize);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private const uint ACCESS_SCHEME = 16;

    public static Guid GetActiveGuid()
    {
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr p) == 0 && p != IntPtr.Zero)
            {
                try { return (Guid)Marshal.PtrToStructure(p, typeof(Guid)); }
                finally { LocalFree(p); }
            }
        }
        catch { }
        return Guid.Empty;
    }

    /// <summary>确保低功耗方案存在；首次创建时复制“节能”方案并把 CPU 最大状态限制到 30%。</summary>
    public static Guid EnsureLowPowerPlan(string savedGuid, out bool created)
    {
        created = false;
        if (Guid.TryParse(savedGuid, out var saved) && saved != Guid.Empty && PlanExists(saved))
            return saved;

        Guid g = DuplicateScheme(EnergySaverGuid);
        if (g == Guid.Empty)
        {
            // 极少数系统不允许复制方案，退回到内置节能方案
            created = true;
            return EnergySaverGuid;
        }

        RunPowerCfg($"-changename {g:D} \"HubSMX 低功耗\"", out _);
        RunPowerCfg($"-setacvalueindex {g:D} SUB_PROCESSOR PROCTHROTTLEMAX 30", out _);
        RunPowerCfg($"-setdcvalueindex {g:D} SUB_PROCESSOR PROCTHROTTLEMAX 30", out _);
        RunPowerCfg($"-setacvalueindex {g:D} SUB_PROCESSOR PROCTHROTTLEMIN 5", out _);
        RunPowerCfg($"-setdcvalueindex {g:D} SUB_PROCESSOR PROCTHROTTLEMIN 5", out _);
        RunPowerCfg($"-setacvalueindex {g:D} SUB_PROCESSOR PERFBOOSTMODE 0", out _);
        RunPowerCfg($"-setdcvalueindex {g:D} SUB_PROCESSOR PERFBOOSTMODE 0", out _);
        created = true;
        return g;
    }

    /// <summary>确保卓越性能方案存在；优先复用系统里已启用的“卓越性能”方案，否则从内置模板复制。</summary>
    public static Guid EnsureUltimatePlan(string savedGuid, out bool created)
    {
        created = false;
        if (Guid.TryParse(savedGuid, out var saved) && saved != Guid.Empty && PlanExists(saved))
            return saved;

        foreach (var g in EnumerateSchemes())
        {
            string name = GetFriendlyName(g);
            if (string.Equals(name, "卓越性能", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Ultimate Performance", StringComparison.OrdinalIgnoreCase))
            {
                if (PlanExists(g)) return g;
            }
        }

        Guid createdGuid = DuplicateScheme(UltimateGuid);
        if (createdGuid != Guid.Empty)
        {
            created = true;
            return createdGuid;
        }
        return Guid.Empty;
    }

    public static string GetFriendlyName(Guid scheme)
    {
        if (scheme == Guid.Empty) return "";
        try
        {
            uint size = 0;
            PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, null, ref size);
            if (size == 0) return "";
            byte[] buf = new byte[size];
            uint rc = PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, buf, ref size);
            if (rc != 0) return "";
            return Encoding.Unicode.GetString(buf, 0, (int)Math.Min(size, (uint)buf.Length)).TrimEnd('\0');
        }
        catch { return ""; }
    }

    private static IEnumerable<Guid> EnumerateSchemes()
    {
        var list = new List<Guid>();
        try
        {
            for (uint i = 0; ; i++)
            {
                byte[] buf = new byte[16];
                uint size = (uint)buf.Length;
                uint rc = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ACCESS_SCHEME, i, buf, ref size);
                if (rc != 0 || size < 16) break;
                list.Add(new Guid(new ReadOnlySpan<byte>(buf, 0, 16)));
            }
        }
        catch { }
        return list;
    }

    public static bool SetActive(Guid scheme, out string error)
    {
        error = "";
        if (scheme == Guid.Empty)
        {
            error = "无效的电源方案";
            return false;
        }

        try
        {
            Guid g = scheme;
            uint rc = PowerSetActiveScheme(IntPtr.Zero, ref g);
            if (rc == 0) return true;
        }
        catch { }

        int code = RunPowerCfg($"-setactive {scheme:D}", out _);
        if (code == 0) return true;
        error = $"切换电源方案失败（powercfg 退出码 {code}）";
        return false;
    }

    private static bool PlanExists(Guid g)
    {
        return RunPowerCfg($"-query {g:D}", out _) == 0;
    }

    private static Guid DuplicateScheme(Guid source)
    {
        if (RunPowerCfg($"-duplicatescheme {source:D}", out string output) != 0) return Guid.Empty;
        foreach (Match m in GuidRx.Matches(output))
        {
            if (Guid.TryParse(m.Value, out var g) && g != source) return g;
        }
        return Guid.Empty;
    }

    private static int RunPowerCfg(string args, out string output)
    {
        output = "";
        try
        {
            var psi = new ProcessStartInfo("powercfg.exe", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return -1;
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(8000))
            {
                try { p.Kill(); } catch { }
                return -2;
            }
            output = (stdout + "\n" + stderr).Trim();
            return p.ExitCode;
        }
        catch (Exception ex)
        {
            output = ex.Message;
            return -3;
        }
    }
}