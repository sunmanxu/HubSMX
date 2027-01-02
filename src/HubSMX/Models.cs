using System;
using System.Collections.Generic;
using System.Linq;

namespace HubSMX;

public enum FanMode
{
    Auto = 0,
    Manual = 1,
    Curve = 2
}

public sealed class CurvePoint
{
    public double T { get; set; }
    public double P { get; set; }

    public CurvePoint() { }
    public CurvePoint(double t, double p) { T = t; P = p; }
    public CurvePoint Clone() => new(T, P);
}

public sealed class ChannelConfig
{
    public FanMode Mode { get; set; } = FanMode.Auto;
    public double ManualPwm { get; set; } = 50;
    public string TempSource { get; set; } = "";
    public List<CurvePoint> Points { get; set; } = new();

    // ---- 曲线调参（借鉴 FanControl / FanCtrl）----
    /// <summary>迟滞（℃）：升温要超过上次变化温度 + 迟滞才提速，降温要低于 - 迟滞才回落。</summary>
    public double Hysteresis { get; set; } = 2;
    /// <summary>响应时间（秒）：目标变化需持续这么久才真正改占空比。</summary>
    public double ResponseSec { get; set; } = 2;
    /// <summary>步进限制（%）：每次实际变化最多升/降多少；0 或 >=100 表示不限制。</summary>
    public double StepPct { get; set; } = 10;
    /// <summary>启动占空比（%）：风扇当前停转（0%）而曲线要求转动时，先给这个值把它踢起来。0 = 不用。</summary>
    public double StartPct { get; set; } = 0;
    /// <summary>停转占空比（%）：曲线算出的目标不高于此值时直接归 0%。0 = 不用。</summary>
    public double StopPct { get; set; } = 0;
    /// <summary>最低占空比（%）：硬下限，曲线和手动都不会低于此值。</summary>
    public double MinPct { get; set; } = 0;
    /// <summary>回避区间下限（%）：目标落在此区间时自动跳到区间外，避开共振异响；0/0 = 关闭。</summary>
    public double AvoidLo { get; set; } = 0;
    public double AvoidHi { get; set; } = 0;

    public ChannelConfig Clone()
    {
        return new ChannelConfig
        {
            Mode = Mode,
            ManualPwm = ManualPwm,
            TempSource = TempSource,
            Points = (Points ?? new List<CurvePoint>()).Select(p => new CurvePoint(p.T, p.P)).ToList(),
            Hysteresis = Hysteresis,
            ResponseSec = ResponseSec,
            StepPct = StepPct,
            StartPct = StartPct,
            StopPct = StopPct,
            MinPct = MinPct,
            AvoidLo = AvoidLo,
            AvoidHi = AvoidHi
        };
    }
}

public sealed class AppConfig
{
    public bool HoverOpen { get; set; } = true;
    /// <summary>全屏悬浮数据看板；默认关闭。</summary>
    public bool FullscreenDashboard { get; set; } = false;
    /// <summary>悬浮看板透明度（0.2~1.0）。</summary>
    public double DashboardOpacity { get; set; } = 0.86;
    /// <summary>顶部悬浮数据看板鼠标穿透：默认开启，点击直接落到下层窗口。</summary>
    public bool DashboardClickThrough { get; set; } = true;
    /// <summary>悬浮看板上次位置；小于 0 表示默认位置（屏幕右上）。</summary>
    public double DashboardLeft { get; set; } = -1;
    public double DashboardTop { get; set; } = -1;
    public int HoverDelayMs { get; set; } = 160;
    public int PollMs { get; set; } = 1500;
    public int ChartMinutes { get; set; } = 10;
    /// <summary>走势图上次选中的指标标签：temp/power/net/disk/mem。</summary>
    public string ChartMode { get; set; } = "power";
        public bool Expanded { get; set; } = false;
    public bool Pinned { get; set; } = false;
    public bool TrayPromoted { get; set; } = false;
    /// <summary>嵌入任务栏的信息条（两行 CPU/GPU、网速、读写、曲线缩略图）。</summary>
    public bool ShowTaskbarStrip { get; set; } = true;
    /// <summary>上次选择的亮度显示器 Id（多屏时记住选择）。</summary>
    public string BrightnessMonitorId { get; set; } = "";
    /// <summary>亮度选择「全部」时，拖动滑块统一调整所有支持 DDC/CI 的显示器。</summary>
    public bool BrightnessAll { get; set; } = false;
    /// <summary>上次写入成功的亮度百分比（部分显示器冷启动读数为 0，有记录时用作显示兜底；默认 0）。</summary>
    public int BrightnessLastPercent { get; set; } = 0;
    public string ActivePreset { get; set; } = "";
    /// <summary>旧版全局共享预设；新版本优先读 ChannelPresets / GlobalPresets，这里保留用于兼容迁移。</summary>
    public Dictionary<string, List<CurvePoint>> FanPresets { get; set; } = new();
    /// <summary>按风扇通道独立保存的一键预设：channelId -> (quiet/low/high -> 曲线)。</summary>
    public Dictionary<string, Dictionary<string, List<CurvePoint>>> ChannelPresets { get; set; } = new();
    /// <summary>全局控制的共享一键预设：quiet/low/high -> 曲线。</summary>
    public Dictionary<string, List<CurvePoint>> GlobalPresets { get; set; } = new();
    /// <summary>各风扇最近选中的预设键。</summary>
    public Dictionary<string, string> ActiveChannelPresets { get; set; } = new();
    /// <summary>全局控制最近选中的预设键；null 表示尚未迁移，空串表示用户明确清空。</summary>
    public string ActiveGlobalPreset { get; set; } = null;
    /// <summary>全局控制开关；开启后用一套曲线控制所有可控风扇。</summary>
    public bool GlobalControl { get; set; } = false;
    /// <summary>全局控制曲线配置；温度源固定为 CPU 封装 / 显卡核心较高温。</summary>
    public ChannelConfig GlobalConfig { get; set; } = new();
    /// <summary>上次在单张风扇卡片里选中的风扇通道 Id。</summary>
    public string SelectedFanId { get; set; } = "";
        /// <summary>手动拖拽后的面板高度（DIP）；0 表示自适应内容高度。</summary>
    public double WindowHeight { get; set; } = 0;
    /// <summary>用户右键隐藏的风扇卡片通道 Id；可在“展开隐藏”里恢复显示。</summary>
    public List<string> HiddenChannels { get; set; } = new();
    /// <summary>任务栏展示条各数值/模块开关（未写入的键使用 TaskbarItems 默认值）。</summary>
    public Dictionary<string, bool> TaskbarItems { get; set; } = new();
    /// <summary>顶栏悬浮看板各数值/模块开关（未写入的键使用 DashboardItems 默认值）。</summary>
    public Dictionary<string, bool> DashboardItems { get; set; } = new();
    /// <summary>是否在主面板显示外设卡片；默认开启。</summary>
    public bool ShowPeripheralCard { get; set; } = true;
    /// <summary>主面板各卡片显示开关（统一在设置页“卡片管理”控制）。</summary>
    public bool ShowTempCard { get; set; } = true;
    public bool ShowChartCard { get; set; } = true;
    public bool ShowFanCard { get; set; } = true;
    public bool ShowPowerCard { get; set; } = true;
    public bool ShowGpuPowerCard { get; set; } = true;
    public bool ShowBrightnessCard { get; set; } = true;
    public bool ShowPerfRankCard { get; set; } = true;
    public bool ShowHealthCard { get; set; } = true;
    public bool ShowDiskHealthCard { get; set; } = true;
    public bool ShowNetDetailCard { get; set; } = true;
    public bool ShowHwInfoCard { get; set; } = true;
    /// <summary>主面板中被右键隐藏的卡片 Key 列表（可用顶栏眼睛按钮临时显示后右键取消隐藏）。</summary>
    public List<string> HiddenCards { get; set; } = new();
    /// <summary>主面板卡片顺序（Key 列表）；为空时使用默认顺序。</summary>
    public List<string> CardOrder { get; set; } = new();
    /// <summary>外设低电量托盘提醒（≤20%）；默认关闭。</summary>
    public bool LowBatteryAlarm { get; set; } = false;
    /// <summary>风扇曲线防抖保护（3℃回差 + 2s 响应 + 缓启动）；默认开启。</summary>
    public bool FanSmoothProtect { get; set; } = true;
    /// <summary>用户自定义的外设显示名称/类型/连接方式，按设备 Key 保存；只覆盖显示，不影响电量查询。</summary>
    public Dictionary<string, PeripheralOverride> PeripheralOverrides { get; set; } = new();
    /// <summary>HubSMX 创建的低功耗电源方案 GUID；空表示尚未创建。</summary>
    public string LowPowerPlanGuid { get; set; } = "";
    /// <summary>卓越性能电源方案 GUID；空表示使用系统内置模板 GUID。</summary>
    public string UltimatePowerPlanGuid { get; set; } = "";

    public Dictionary<string, ChannelConfig> Channels { get; set; } = new();
    /// <summary>CPU 温度来源：auto=硬件优先（LHM/EC）再回退 ACPI，lhm=仅硬件/EC，acpi=仅 ACPI 温区。</summary>
    public string CpuTempSource { get; set; } = "auto";
    /// <summary>显卡温度来源：auto=自动（独显优先，失败回退其它显卡/驱动），dgpu=仅独显，igpu=仅核显。</summary>
    public string GpuTempSource { get; set; } = "auto";
    /// <summary>蓝牙手环筛选关键字：手环名称或蓝牙地址尾号；留空自动识别小米手环。</summary>
    public string BandDeviceFilter { get; set; } = "";
}

/// <summary>任务栏展示条可开关的数值项；顺序即设置页显示顺序（原有项在前，绿框新增项在后）。</summary>
public sealed class TaskbarItemDef
{
    public string Key { get; }
    public string Label { get; }
    public bool DefaultOn { get; }
    public TaskbarItemDef(string key, string label, bool defaultOn)
    {
        Key = key; Label = label; DefaultOn = defaultOn;
    }
}

public static class TaskbarItems
{
    public static readonly TaskbarItemDef[] All =
    {
        // 当前任务栏展示条已有项（默认开启）
        new("cpu_gpu", "CPU/GPU 温度功率", true),
        new("load_volt", "CPU/GPU 利用率电压", true),
        new("memory", "物理/提交内存", true),
        new("disk", "磁盘读写", true),
        new("net", "网络上下行", true),
        new("net_today", "今日上传/下载总量", true),
        new("power_chart", "C+G 功率曲线", true),
        new("band_hr", "手环心率", true),
        // 原主面板附加参数（已从主面板移入设置页，可按需添加到任务栏，默认关闭）
        new("mb_temp", "主板温度", false),
        new("cpu_socket_temp", "CPU 座温度", false),
        new("vrm_temp", "VRM 温度", false),
        new("pch_temp", "PCH 温度", false),
        new("mem_temp", "内存温度", false),
        new("ssd_temp", "SSD 温度", false),
        new("vram", "显存占用", false),
    };

    public static bool IsOn(AppConfig cfg, string key)
    {
        if (cfg?.TaskbarItems != null && cfg.TaskbarItems.TryGetValue(key, out bool v)) return v;
        foreach (var d in All) if (d.Key == key) return d.DefaultOn;
        return false;
    }

    public static void Set(AppConfig cfg, string key, bool on)
    {
        if (cfg == null) return;
        cfg.TaskbarItems ??= new();
        cfg.TaskbarItems[key] = on;
    }
}

/// <summary>顶栏悬浮看板可开关的模块；键名尽量与任务栏看板内容保持一致，设置页使用同一种“选项 + 实时数值”行。</summary>
public static class DashboardItems
{
    public static readonly TaskbarItemDef[] All =
    {
        new("fps", "FPS / 1% Low", true),
        new("cpu_gpu", "CPU/GPU 温度功率", true),
        new("memory", "内存占用", true),
        new("vram", "显存占用", true),
        new("disk", "磁盘读写", true),
        new("net", "网络上下行", true),
        new("time", "当前时间", true),
        new("band_hr", "手环心率", true),
    };

    public static bool IsOn(AppConfig cfg, string key)
    {
        if (cfg?.DashboardItems != null && cfg.DashboardItems.TryGetValue(key, out bool v)) return v;
        foreach (var d in All) if (d.Key == key) return d.DefaultOn;
        return false;
    }

    public static void Set(AppConfig cfg, string key, bool on)
    {
        if (cfg == null) return;
        cfg.DashboardItems ??= new();
        cfg.DashboardItems[key] = on;
    }
}

public static class CurveMath
{
    public static double Eval(IReadOnlyList<CurvePoint> pts, double temp)
    {
        if (pts == null || pts.Count == 0) return 50;
        if (temp <= pts[0].T) return pts[0].P;
        if (temp >= pts[pts.Count - 1].T) return pts[pts.Count - 1].P;
        for (int i = 1; i < pts.Count; i++)
        {
            if (temp <= pts[i].T)
            {
                var a = pts[i - 1];
                var b = pts[i];
                double span = b.T - a.T;
                if (span <= 0.0001) return b.P;
                double k = (temp - a.T) / span;
                return a.P + (b.P - a.P) * k;
            }
        }
        return pts[pts.Count - 1].P;
    }

    /// <summary>回避区间：落在 [lo, hi] 内时跳到更近的一侧外面。</summary>
    public static double SnapAvoid(double pct, double lo, double hi)
    {
        if (hi <= lo + 0.4) return pct;
        if (pct < lo || pct > hi) return pct;
        double mid = (lo + hi) / 2;
        return pct <= mid ? lo - 1 : hi + 1;
    }

    public static List<CurvePoint> Normalize(IEnumerable<CurvePoint> src)
    {
        var list = src.Select(p => p.Clone()).OrderBy(p => p.T).ToList();
        if (list.Count == 0) list = CurvePresets.Get("balanced").Select(p => new CurvePoint(p.T, p.P)).ToList();
        foreach (var p in list)
        {
            p.T = Math.Clamp(p.T, 30, 95);
            p.P = Math.Clamp(p.P, 0, 100);
        }
        // 温度升高时占空比只能不降：前面的点不能高于后面的点，最多齐平
        double prevP = 0;
        foreach (var p in list)
        {
            if (p.P < prevP) p.P = prevP;
            prevP = p.P;
        }
        return list;
    }
}

public static class CurvePresets
{
    public static readonly (string Key, string Label)[] All =
    {
        ("quiet", "静音"),
        ("low", "低速"),
        ("high", "高速")
    };

    /// <summary>把旧版 balanced/performance/full 等键统一映射到新的三档预设。</summary>
    public static string NormalizeKey(string key)
    {
        switch ((key ?? "").Trim().ToLowerInvariant())
        {
            case "quiet": return "quiet";
            case "low":
            case "balanced": return "low";
            case "high":
            case "performance":
            case "full": return "high";
            default: return "";
        }
    }

    public static string Label(string key)
    {
        string norm = NormalizeKey(key);
        foreach (var (k, l) in All) if (k == norm) return l;
        return "低速";
    }

    public static List<CurvePoint> Get(string key)
    {
        switch (NormalizeKey(key))
        {
            case "quiet":
                return new List<CurvePoint> { new(30, 0), new(55, 0), new(63, 27), new(75, 70), new(85, 100) };
            case "high":
                return new List<CurvePoint> { new(30, 42), new(48, 50), new(62, 59), new(75, 75), new(85, 100) };
            case "low":
            default:
                return new List<CurvePoint> { new(30, 22), new(50, 28), new(62, 42), new(75, 70), new(85, 100) };
        }
    }
}

public static class TempSources
{
    public const string GlobalKey = "global.max";

    public static readonly (string Key, string Label)[] All =
    {
        (GlobalKey, "CPU/GPU 最高温"),
        ("cpu.package", "CPU 封装"),
        ("cpu.max", "CPU 核心最高"),
        ("gpu.core", "显卡核心"),
        ("gpu.hotspot", "显卡热点"),
        ("mb.cpu", "主板 CPU"),
        ("mb.system", "主板系统"),
        ("mb.vrm", "VRM 供电"),
        ("mb.pch", "PCH 温度"),
        ("disk.max", "硬盘温度"),
        ("mem.dimm", "内存温度")
    };

    public static string Label(string key)
    {
        foreach (var (k, l) in All) if (k == key) return l;
        return key ?? "";
    }

    public static bool AllowedForKind(string kind, string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        if (kind == "global") return key == GlobalKey;
        if (key == GlobalKey) return false;
        if (kind == "cpu") return key == "cpu.package" || key == "cpu.max";
        if (kind == "gpu") return key == "gpu.core" || key == "gpu.hotspot";
        if (kind == "sys") return key == "cpu.package" || key == "cpu.max" || key == "mb.pch" || key == "disk.max" || key == "mem.dimm";
        return true;
    }

    public static string DefaultFor(string kind)
    {
        switch (kind)
        {
            case "global": return GlobalKey;
            case "cpu": return "cpu.package";
            case "gpu": return "gpu.core";
            case "sys": return "cpu.package";
            default: return "mb.system";
        }
    }
}