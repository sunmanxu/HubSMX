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
    /// <summary>迟滞（°C）：升温要超过上次变化温度 + 迟滞才提速，降温要低于 - 迟滞才回落。</summary>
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
    public int HoverDelayMs { get; set; } = 160;
    public int PollMs { get; set; } = 1500;
    public bool AlarmEnabled { get; set; } = true;
    public double CpuLimit { get; set; } = 92;
    public double GpuLimit { get; set; } = 85;
    public bool LogCsv { get; set; } = false;
    public bool Expanded { get; set; } = false;
    public bool Pinned { get; set; } = false;
    public bool TrayPromoted { get; set; } = false;
    /// <summary>嵌入任务栏的信息条（温度、转速、曲线缩略图）。</summary>
    public bool ShowTaskbarStrip { get; set; } = true;
    /// <summary>上次选择的亮度显示器 Id（多屏时记住选择）。</summary>
    public string BrightnessMonitorId { get; set; } = "";
    /// <summary>上次写入成功的亮度百分比（部分显示器冷启动读数为 0，有记录时用作显示兜底；默认 0）。</summary>
    public int BrightnessLastPercent { get; set; } = 0;
    public string ActivePreset { get; set; } = "";
    /// <summary>手动拖拽后的面板高度（DIP）；0 表示自适应内容高度。</summary>
    public double WindowHeight { get; set; } = 0;

    // ---- 场景自动化 ----
    /// <summary>渲染/高负载时自动切性能模式，结束后恢复原来的通道设置。</summary>
    public bool SceneAuto { get; set; } = false;
    /// <summary>场景触发时套用的预设：quiet / balanced / performance / full。</summary>
    public string ScenePreset { get; set; } = "performance";
    /// <summary>触发场景的进程名关键词（逗号分隔，不区分大小写、忽略 .exe）。</summary>
    public string SceneProcs { get; set; } = "3dsmax,blender,unrealeditor";

    public Dictionary<string, ChannelConfig> Channels { get; set; } = new();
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
        return list;
    }
}

public static class CurvePresets
{
    public static readonly (string Key, string Label)[] All =
    {
        ("quiet", "静音"),
        ("balanced", "均衡"),
        ("performance", "性能")
    };

    public static string Label(string key)
    {
        foreach (var (k, l) in All) if (k == key) return l;
        return "均衡";
    }

    public static List<CurvePoint> Get(string key)
    {
        switch (key)
        {
            case "quiet":
                return new List<CurvePoint> { new(30, 22), new(50, 28), new(62, 42), new(75, 70), new(85, 100) };
            case "performance":
                return new List<CurvePoint> { new(30, 45), new(45, 60), new(55, 75), new(65, 90), new(75, 100) };
            case "balanced":
            default:
                return new List<CurvePoint> { new(30, 30), new(45, 38), new(60, 55), new(72, 78), new(85, 100) };
        }
    }
}

public static class TempSources
{
    public static readonly (string Key, string Label)[] All =
    {
        ("cpu.package", "CPU 封装"),
        ("cpu.max", "CPU 核心最高"),
        ("gpu.core", "显卡核心"),
        ("gpu.hotspot", "显卡热点"),
        ("mb.cpu", "主板 CPU"),
        ("mb.system", "主板系统"),
        ("mb.vrm", "VRM 供电"),
        ("mb.pch", "主板 PCH"),
        ("mem.dimm", "内存")
    };

    public static string Label(string key)
    {
        foreach (var (k, l) in All) if (k == key) return l;
        return key ?? "";
    }

    public static string DefaultFor(string kind)
    {
        switch (kind)
        {
            case "cpu": return "cpu.package";
            case "gpu": return "gpu.core";
            default: return "mb.system";
        }
    }
}