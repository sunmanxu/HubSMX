using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using LibreHardwareMonitor.Hardware;

namespace HubSMX;

public sealed class MemorySettings : ISettings
{
    private readonly Dictionary<string, string> _values = new();

    public bool Contains(string name) => _values.ContainsKey(name);
    public string GetValue(string name, string value) => _values.TryGetValue(name, out var v) ? v : value;
    public void SetValue(string name, string value) => _values[name] = value;
    public void Remove(string name) => _values.Remove(name);
}

public sealed class ChannelView
{
    public string Id;
    public string Name;
    public string Kind;
    public bool CanControl;
    public bool HasFan;
    public double? Rpm;
    public double? Pwm;
    public double MinPwm;
    public double MaxPwm;
    public FanMode Mode;
    public string TempSource;
    public double? TargetPwm;
    public bool AlarmOverride;
    public double[] RpmHistory;
}

public sealed class SensorSnapshot
{
    public DateTime Time = DateTime.Now;
    public bool Ready;
    public string Error;

    public double? CpuTemp;
    public double? CpuCoreMax;
    public double? CpuLoad;
    public double? CpuPower;
    public double? GpuTemp;
    public double? GpuHotspot;
    public double? GpuLoad;
    public double? GpuPower;
    public double? MbCpuTemp;
    public double? MbSystemTemp;
    public double? VrmTemp;
    public double? PchTemp;
    public double? MemTemp;
    public double? MemUsedPct;

    public double[] CpuTempHistory;
    public double[] GpuTempHistory;
    /// <summary>约 10 分钟的长走势，用于主面板历史图。</summary>
    public double[] CpuTrend;
    public double[] GpuTrend;

    public List<ChannelView> Channels = new();
    public Dictionary<string, double?> TempsByKey = new();

    public bool AlarmActive;
    public string AlarmText;
    public string ActivePreset;
    public bool CsvLogging;

    public bool SceneActive;
    public string SceneText;
    public bool BoostActive;
    public int BoostRemainingSec;
}

public sealed class FanService : IDisposable
{
    private sealed class Channel
    {
        public string Id;
        public string Name;
        public string Kind;
        public string HardwareName;
        public ISensor ControlSensor;
        public IControl Control;
        public ISensor FanSensor;
        public double MinPwm;
        public double MaxPwm;
        public bool HasControl => Control != null;
        public bool EverHadRpm;

        public double? Rpm;
        public double? Pwm;
        public double? TargetPwm;
        public double? LastWritten;
        public DateTime LastWrite = DateTime.MinValue;
        public readonly Queue<double> RpmHistory = new();

        // 曲线调参运行时状态
        public double? OutPwm;
        public double LastChangeTemp = double.NaN;
        public double PendingTarget;
        public DateTime PendingSince = DateTime.MinValue;
        public bool HasPending;
    }

    private const int TrendMax = 400;

    private readonly AppConfig _cfg;
    private readonly Computer _computer;
    private readonly object _pollLock = new();
    private readonly List<Channel> _channels = new();
    private readonly Dictionary<string, Channel> _channelById = new();
    private readonly List<IHardware> _memHws = new();
    private IHardware _cpuHw;
    private IHardware _mbHw;
    private IHardware _sioHw;
    private IHardware _gpuHw;

    private readonly List<double> _cpuHist = new();
    private readonly List<double> _gpuHist = new();
    private readonly List<double> _cpuTrend = new();
    private readonly List<double> _gpuTrend = new();
    private Timer _timer;
    private volatile bool _running;
    private bool _alarmActive;
    private bool _alarmJustCleared;
    private string _alarmText = "";
    private int _tick;
    private StreamWriter _logWriter;
    private string _logDay = "";

    // 加速（Boost 限时）
    private Dictionary<string, ChannelConfig> _boostSnap;
    private string _boostPrevPreset = "";
    private DateTime? _boostUntil;

    // 场景自动（渲染/高负载）
    private bool _sceneActive;
    private string _sceneName = "";
    private string _scenePrevPreset = "";
    private Dictionary<string, ChannelConfig> _sceneSnap;
    private bool _sceneSuppressed;
    private DateTime? _highSince;
    private DateTime? _quietSince;
    private bool _procPresent;
    private DateTime _lastProcCheck = DateTime.MinValue;

    public event Action<string> AlarmTriggered;
    public event Action<SensorSnapshot> SnapshotReady;
    public SensorSnapshot Latest { get; private set; } = new();
    public string HwSummary { get; private set; } = "";

    /// <summary>系统从睡眠/休眠唤醒后调用：清掉缓存的写入状态并立刻重放当前模式（睡眠常会把主板 PWM 重置回 BIOS 默认）。</summary>
    public void OnSystemResume()
    {
        lock (_pollLock)
        {
            foreach (var ch in _channels)
            {
                ch.LastWritten = null;
                ch.LastWrite = DateTime.MinValue;
                ch.OutPwm = null;
                ch.HasPending = false;
                ch.LastChangeTemp = double.NaN;
            }
        }
        Kick();
    }

    public FanService(AppConfig cfg)
    {
        _cfg = cfg;
        _computer = new Computer(new MemorySettings())
        {
            IsCpuEnabled = true,
            IsMotherboardEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = true,
            IsControllerEnabled = false,
            IsStorageEnabled = false,
            IsNetworkEnabled = false,
            IsPsuEnabled = false,
            IsBatteryEnabled = false
        };
        _computer.Open();
        Discover();
        _running = true;
        _timer = new Timer(_ => PollSafe(), null, 200, Timeout.Infinite);
    }

    public void Kick()
    {
        // 记下“立刻再采一轮”的请求：即使当前正有一轮采样在跑，结束后也会马上补采 + 立即下发控制
        _kickPending = true;
        if (_running)
        {
            try { _timer?.Change(10, Timeout.Infinite); } catch { }
        }
    }

    private volatile bool _kickPending;

    private void Discover()
    {
        foreach (var hw in _computer.Hardware)
        {
            switch (hw.HardwareType)
            {
                case HardwareType.Cpu:
                    _cpuHw = hw;
                    break;
                case HardwareType.Motherboard:
                    _mbHw = hw;
                    break;
                case HardwareType.GpuNvidia:
                    _gpuHw = hw;
                    break;
                case HardwareType.Memory:
                    if (hw.Name != "Virtual Memory" && hw.Name != "Total Memory")
                        _memHws.Add(hw);
                    break;
            }
        }

        if (_mbHw != null)
        {
            _mbHw.Update();
            foreach (var sub in _mbHw.SubHardware)
            {
                sub.Update();
                if (_sioHw == null && sub.Sensors.Any(s => s.SensorType == SensorType.Control))
                    _sioHw = sub;
            }
        }

        if (_sioHw != null)
        {
            var ctrlSensors = _sioHw.Sensors
                .Where(s => s.SensorType == SensorType.Control)
                .OrderBy(s => s.Index)
                .ToList();

            foreach (var cs in ctrlSensors)
            {
                var ch = new Channel
                {
                    Id = "sio:" + cs.Index.ToString(CultureInfo.InvariantCulture),
                    Name = cs.Name,
                    HardwareName = _sioHw.Name,
                    ControlSensor = cs,
                    Control = cs.Control,
                    FanSensor = _sioHw.Sensors.FirstOrDefault(f => f.SensorType == SensorType.Fan && f.Name == cs.Name),
                    MinPwm = cs.Control != null ? cs.Control.MinSoftwareValue : 0,
                    MaxPwm = cs.Control != null ? cs.Control.MaxSoftwareValue : 100
                };
                ch.Kind = ClassifyKind(cs.Name);
                AddChannel(ch);
            }
        }

        if (_gpuHw != null)
        {
            _gpuHw.Update();
            var gcs = _gpuHw.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Control && s.Control != null);
            if (gcs != null)
            {
                var ch = new Channel
                {
                    Id = "gpu:0",
                    Name = "GPU Fan",
                    Kind = "gpu",
                    HardwareName = _gpuHw.Name,
                    ControlSensor = gcs,
                    Control = gcs.Control,
                    FanSensor = _gpuHw.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Fan && s.Name == gcs.Name),
                    MinPwm = gcs.Control.MinSoftwareValue,
                    MaxPwm = gcs.Control.MaxSoftwareValue
                };
                AddChannel(ch);
            }
        }

        string cpuName = _cpuHw?.Name ?? "CPU";
        string gpuName = _gpuHw?.Name ?? "GPU";
        HwSummary = $"{cpuName} · {gpuName}";
    }

    private void AddChannel(Channel ch)
    {
        _channels.Add(ch);
        _channelById[ch.Id] = ch;
        GetCfg(ch);
    }

    private static string ClassifyKind(string lhmName)
    {
        if (lhmName.StartsWith("CPU", StringComparison.OrdinalIgnoreCase)) return "cpu";
        if (lhmName.StartsWith("Pump", StringComparison.OrdinalIgnoreCase)) return "pump";
        if (lhmName.StartsWith("GPU", StringComparison.OrdinalIgnoreCase)) return "gpu";
        return "sys";
    }

    public static string DisplayName(string lhmName, string kind)
    {
        if (lhmName == "CPU Fan") return "CPU 风扇";
        if (lhmName == "Pump Fan") return "水泵接口";
        if (lhmName == "GPU Fan") return "显卡风扇";
        if (lhmName.StartsWith("System Fan #", StringComparison.OrdinalIgnoreCase))
            return "机箱风扇 " + lhmName.Substring("System Fan ".Length);
        return lhmName;
    }

    private ChannelConfig GetCfg(Channel ch)
    {
        if (!_cfg.Channels.TryGetValue(ch.Id, out var cc) || cc == null)
        {
            cc = new ChannelConfig
            {
                Mode = FanMode.Auto,
                ManualPwm = Math.Clamp(45, ch.MinPwm, ch.MaxPwm),
                TempSource = TempSources.DefaultFor(ch.Kind),
                Points = CurvePresets.Get("balanced")
            };
            _cfg.Channels[ch.Id] = cc;
        }
        if (string.IsNullOrEmpty(cc.TempSource)) cc.TempSource = TempSources.DefaultFor(ch.Kind);
        if (cc.Points == null || cc.Points.Count < 2) cc.Points = CurvePresets.Get("balanced");
        return cc;
    }

    private static double? Read(IHardware hw, SensorType type, string name)
    {
        if (hw == null) return null;
        foreach (var s in hw.Sensors)
            if (s.SensorType == type && s.Name == name) return s.Value;
        return null;
    }

    private static double? ReadAny(IHardware hw, SensorType type, params string[] names)
    {
        foreach (var n in names)
        {
            var v = Read(hw, type, n);
            if (v.HasValue) return v;
        }
        return null;
    }

    private void PollSafe()
    {
        if (!_running) return;
        lock (_pollLock)
        {
            if (!_running) return;
            try
            {
                Poll();
                Latest.Error = null;
            }
            catch (Exception ex)
            {
                Latest.Error = ex.Message;
            }
        }
        if (_running)
        {
            bool kick = _kickPending;
            _kickPending = false;
            try { _timer?.Change(kick ? 20 : Math.Max(500, _cfg.PollMs), Timeout.Infinite); } catch { }
        }
    }

    private void Poll()
    {
        _tick++;
        var now = DateTime.UtcNow;
        // 更新传感器
        try { _cpuHw?.Update(); } catch { }
        try
        {
            if (_mbHw != null)
            {
                _mbHw.Update();
                foreach (var sub in _mbHw.SubHardware) sub.Update();
            }
        }
        catch { }
        try { _gpuHw?.Update(); } catch { }
        if (_tick % 2 == 1)
        {
            foreach (var m in _memHws)
            {
                try { m.Update(); } catch { }
            }
        }

        var snap = new SensorSnapshot { Time = DateTime.Now, Ready = true };

        snap.CpuTemp = ReadAny(_cpuHw, SensorType.Temperature, "CPU Package", "Core Max", "Core Average");
        snap.CpuCoreMax = Read(_cpuHw, SensorType.Temperature, "Core Max");
        snap.CpuLoad = ReadAny(_cpuHw, SensorType.Load, "CPU Total");
        snap.CpuPower = Read(_cpuHw, SensorType.Power, "CPU Package");

        snap.GpuTemp = Read(_gpuHw, SensorType.Temperature, "GPU Core");
        snap.GpuHotspot = Read(_gpuHw, SensorType.Temperature, "GPU Hot Spot");
        snap.GpuLoad = Read(_gpuHw, SensorType.Load, "GPU Core");
        snap.GpuPower = ReadAny(_gpuHw, SensorType.Power, "GPU Package", "GPU Power");

        snap.MbCpuTemp = Read(_sioHw, SensorType.Temperature, "CPU");
        snap.MbSystemTemp = Read(_sioHw, SensorType.Temperature, "System");
        snap.VrmTemp = Read(_sioHw, SensorType.Temperature, "VRM MOS");
        snap.PchTemp = Read(_sioHw, SensorType.Temperature, "PCH");

        double? memMax = null;
        foreach (var m in _memHws)
        {
            foreach (var s in m.Sensors)
            {
                if (s.SensorType == SensorType.Temperature && s.Value.HasValue && s.Name.StartsWith("DIMM", StringComparison.OrdinalIgnoreCase))
                {
                    if (!memMax.HasValue || s.Value.Value > memMax.Value) memMax = s.Value;
                }
            }
        }
        snap.MemTemp = memMax;

        foreach (var hw in _computer.Hardware)
        {
            if (hw.HardwareType == HardwareType.Memory && hw.Name == "Total Memory")
            {
                snap.MemUsedPct = Read(hw, SensorType.Load, "Memory");
                break;
            }
        }

        snap.TempsByKey["cpu.package"] = snap.CpuTemp;
        snap.TempsByKey["cpu.max"] = snap.CpuCoreMax ?? snap.CpuTemp;
        snap.TempsByKey["gpu.core"] = snap.GpuTemp;
        snap.TempsByKey["gpu.hotspot"] = snap.GpuHotspot;
        snap.TempsByKey["mb.cpu"] = snap.MbCpuTemp;
        snap.TempsByKey["mb.system"] = snap.MbSystemTemp;
        snap.TempsByKey["mb.vrm"] = snap.VrmTemp;
        snap.TempsByKey["mb.pch"] = snap.PchTemp;
        snap.TempsByKey["mem.dimm"] = snap.MemTemp;

        // 高温保护判断
        bool hot = false;
        string alarmMsg = "";
        if (_cfg.AlarmEnabled)
        {
            if (snap.CpuTemp.HasValue && snap.CpuTemp.Value >= _cfg.CpuLimit) { hot = true; alarmMsg = $"CPU 已达 {snap.CpuTemp.Value:0}°C"; }
            if (snap.GpuTemp.HasValue && snap.GpuTemp.Value >= _cfg.GpuLimit)
            {
                hot = true;
                alarmMsg = string.IsNullOrEmpty(alarmMsg) ? $"显卡已达 {snap.GpuTemp.Value:0}°C" : alarmMsg + $"、显卡已达 {snap.GpuTemp.Value:0}°C";
            }
        }

        if (hot && !_alarmActive)
        {
            _alarmActive = true;
            _alarmText = alarmMsg + "，所有风扇已临时拉满";
            try { AlarmTriggered?.Invoke(_alarmText); } catch { }
        }
        else if (_alarmActive)
        {
            bool cpuCool = !snap.CpuTemp.HasValue || snap.CpuTemp.Value < _cfg.CpuLimit - 4;
            bool gpuCool = !snap.GpuTemp.HasValue || snap.GpuTemp.Value < _cfg.GpuLimit - 4;
            if (!hot && cpuCool && gpuCool) { _alarmActive = false; _alarmText = ""; _alarmJustCleared = true; }
        }
        snap.AlarmActive = _alarmActive;
        snap.AlarmText = _alarmText;

        // 加速到期自动恢复
        if (_boostUntil.HasValue && now >= _boostUntil.Value) CancelBoostCore();

        // 场景自动（渲染 / 高负载）
        EvaluateScene(snap, now);

        bool forceAll = _alarmActive;
        bool boost = BoostActive;

        // 应用风扇控制
        foreach (var ch in _channels)
        {
            try
            {
                var rpm = ch.FanSensor?.Value;
                ch.Rpm = rpm;
                double? pwm = ch.ControlSensor?.Value;
                ch.Pwm = pwm;
                if (rpm.HasValue && rpm.Value > 0)
                {
                    ch.EverHadRpm = true;
                    ch.RpmHistory.Enqueue(rpm.Value);
                    while (ch.RpmHistory.Count > 90) ch.RpmHistory.Dequeue();
                }

                var cc = GetCfg(ch);
                if (ch.HasControl)
                {
                    bool wantSoftware = forceAll || boost || cc.Mode != FanMode.Auto;
                    if (cc.Mode == FanMode.Auto && !forceAll && !boost) ch.OutPwm = null;
                    if (wantSoftware)
                    {
                        double? rawTarget;
                        if (forceAll) rawTarget = 100;
                        else if (boost) rawTarget = 100;
                        else if (cc.Mode == FanMode.Manual)
                        {
                            rawTarget = cc.ManualPwm;
                            ch.OutPwm = null;
                        }
                        else
                        {
                            double? t = cc.TempSource != null && snap.TempsByKey.TryGetValue(cc.TempSource, out var tv) ? tv : null;
                            rawTarget = t.HasValue ? TunedCurve(ch, cc, t.Value, now) : ch.MinPwm;
                        }

                        if (rawTarget.HasValue)
                        {
                            double want = rawTarget.Value;
                            double low = Math.Max(ch.MinPwm, Math.Max(0, Math.Min(100, cc.MinPct)));
                            double target = want <= 0.5 ? 0 : Math.Clamp(Math.Round(want), low, ch.MaxPwm);

                            // 显卡 0% 释放控制权，交还驱动才能进入 0-RPM 停转
                            if (ch.Kind == "gpu" && target <= 0.5 && !forceAll && !boost)
                            {
                                ch.TargetPwm = 0;
                                ch.LastWritten = null;
                                if (ch.Control.ControlMode == ControlMode.Software)
                                {
                                    ch.Control.SetDefault();
                                    ch.LastWrite = now;
                                }
                            }
                            else
                            {
                                target = Math.Clamp(target, ch.MinPwm, ch.MaxPwm);
                                ch.TargetPwm = target;

                                var mode = ch.Control.ControlMode;
                                bool needWrite = mode != ControlMode.Software || !ch.LastWritten.HasValue || Math.Abs(ch.LastWritten.Value - target) >= 0.6;
                                if (needWrite && (mode != ControlMode.Software || (DateTime.UtcNow - ch.LastWrite).TotalMilliseconds >= 600))
                                {
                                    ch.Control.SetSoftware((float)target);
                                    ch.LastWritten = target;
                                    ch.LastWrite = DateTime.UtcNow;
                                }
                            }
                        }
                    }
                    else
                    {
                        ch.TargetPwm = null;
                        ch.LastWritten = null;
                        ch.OutPwm = null;
                        if (ch.Control.ControlMode == ControlMode.Software)
                        {
                            ch.Control.SetDefault();
                            ch.LastWrite = DateTime.UtcNow;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                snap.Error = ex.Message;
            }
        }
        if (_alarmJustCleared)
        {
            _alarmJustCleared = false;
            foreach (var ch in _channels) { ch.OutPwm = null; ch.HasPending = false; }
        }

        // 历史曲线
        if (snap.CpuTemp.HasValue)
        {
            _cpuHist.Add(snap.CpuTemp.Value);
            while (_cpuHist.Count > 90) _cpuHist.RemoveAt(0);
            _cpuTrend.Add(snap.CpuTemp.Value);
            while (_cpuTrend.Count > TrendMax) _cpuTrend.RemoveAt(0);
        }
        if (snap.GpuTemp.HasValue)
        {
            _gpuHist.Add(snap.GpuTemp.Value);
            while (_gpuHist.Count > 90) _gpuHist.RemoveAt(0);
            _gpuTrend.Add(snap.GpuTemp.Value);
            while (_gpuTrend.Count > TrendMax) _gpuTrend.RemoveAt(0);
        }
        snap.CpuTempHistory = _cpuHist.ToArray();
        snap.GpuTempHistory = _gpuHist.ToArray();
        snap.CpuTrend = _cpuTrend.ToArray();
        snap.GpuTrend = _gpuTrend.ToArray();

        // 通道视图
        foreach (var ch in _channels)
        {
            var cc = GetCfg(ch);
            snap.Channels.Add(new ChannelView
            {
                Id = ch.Id,
                Name = DisplayName(ch.Name, ch.Kind),
                Kind = ch.Kind,
                CanControl = ch.HasControl,
                HasFan = ch.EverHadRpm || (ch.Rpm.HasValue && ch.Rpm.Value > 0),
                Rpm = ch.Rpm,
                Pwm = ch.Pwm,
                MinPwm = ch.MinPwm,
                MaxPwm = ch.MaxPwm,
                Mode = cc.Mode,
                TempSource = cc.TempSource,
                TargetPwm = ch.TargetPwm,
                AlarmOverride = _alarmActive && ch.HasControl,
                RpmHistory = ch.RpmHistory.ToArray()
            });
        }

        snap.ActivePreset = _cfg.ActivePreset;
        snap.CsvLogging = _cfg.LogCsv;
        snap.SceneActive = _sceneActive;
        snap.SceneText = _sceneActive ? _sceneName : "";
        snap.BoostActive = boost;
        snap.BoostRemainingSec = BoostRemainingSec;

        if (_cfg.LogCsv) WriteCsv(snap);

        Latest = snap;
        WriteStatus(snap);
        try { SnapshotReady?.Invoke(snap); } catch { }
    }

    // ---------- 曲线调参（迟滞 / 响应时间 / 步进 / 起停 / 回避点） ----------

    private double TunedCurve(Channel ch, ChannelConfig cc, double temp, DateTime now)
    {
        double raw = CurveMath.Eval(cc.Points, temp);
        raw = CurveMath.SnapAvoid(raw, cc.AvoidLo, cc.AvoidHi);
        raw = Math.Clamp(Math.Round(raw), 0, 100);
        double minPct = Math.Clamp(cc.MinPct, 0, 100);
        if (raw < minPct) raw = minPct;
        if (cc.StopPct > 0.5 && raw <= cc.StopPct && cc.StopPct > minPct + 0.5) raw = 0;

        double cur = ch.OutPwm ?? double.NaN;
        if (double.IsNaN(cur))
        {
            if (cc.StartPct > 0.5 && raw > 0.5) raw = Math.Max(raw, Math.Clamp(cc.StartPct, 0, 100));
            ch.OutPwm = raw;
            ch.LastChangeTemp = temp;
            ch.HasPending = false;
            return raw;
        }

        // 当前停转但曲线要求转动：用启动占空比踢起来
        if (cc.StartPct > 0.5 && cur <= 0.5 && raw > 0.5)
            raw = Math.Max(raw, Math.Clamp(cc.StartPct, 0, 100));

        double cand = raw;
        if (Math.Abs(cand - cur) < 0.6)
        {
            ch.HasPending = false;
            return cur;
        }

        bool dirUp = cand > cur;
        bool pass;
        if (ch.HasPending && ((ch.PendingTarget > cur + 0.5) == dirUp))
        {
            // 已在等待中的同向变化直接通过，不再被滞回重复拦截（温度抖动不会把响应计时清零）
            pass = true;
        }
        else
        {
            double hyst = Math.Max(0, cc.Hysteresis);
            if (double.IsNaN(ch.LastChangeTemp)) pass = true;
            else if (dirUp) pass = temp >= ch.LastChangeTemp + hyst;
            else pass = temp <= ch.LastChangeTemp - hyst;
            // 极端高温直接放行，避免滞回卡住散热
            if (!pass && temp >= 90 && dirUp) pass = true;
        }
        if (!pass)
        {
            ch.HasPending = false;
            return cur;
        }

        if (!ch.HasPending)
        {
            ch.HasPending = true;
            ch.PendingTarget = cand;
            ch.PendingSince = now;
            if (cc.ResponseSec > 0.05) return cur;
        }
        else
        {
            bool prevUp = ch.PendingTarget > cur + 0.5;
            if (prevUp != dirUp) ch.PendingSince = now; // 方向反转：响应时间重新计
            ch.PendingTarget = cand;
        }
        if (cc.ResponseSec > 0.05 && (now - ch.PendingSince).TotalSeconds < cc.ResponseSec)
            return cur;

        double step = cc.StepPct;
        double next = cand;
        if (step > 0.5 && step < 99.5)
        {
            if (next > cur) next = Math.Min(next, cur + step);
            else next = Math.Max(next, cur - step);
        }
        next = Math.Clamp(Math.Round(next), 0, 100);
        ch.OutPwm = next;
        ch.LastChangeTemp = temp;
        if (Math.Abs(next - cand) >= 0.6)
        {
            // 步进还没走完，下一轮响应时间到后继续
            ch.PendingTarget = cand;
            ch.PendingSince = now;
            ch.HasPending = true;
        }
        else
        {
            ch.HasPending = false;
        }
        return next;
    }

    public void ResetCurveState(string id)
    {
        if (_channelById.TryGetValue(id, out var ch))
        {
            ch.OutPwm = null;
            ch.HasPending = false;
            ch.LastChangeTemp = double.NaN;
        }
    }

    // ---------- 加速 Boost ----------

    public bool BoostActive => _boostUntil.HasValue && DateTime.UtcNow < _boostUntil.Value;
    public int BoostRemainingSec => _boostUntil.HasValue ? Math.Max(0, (int)Math.Ceiling((_boostUntil.Value - DateTime.UtcNow).TotalSeconds)) : 0;

    public void StartBoost(int minutes)
    {
        if (minutes <= 0) { CancelBoost(); return; }
        if (!BoostActive)
        {
            _boostSnap = CloneChannels();
            _boostPrevPreset = _cfg.ActivePreset;
        }
        _boostUntil = DateTime.UtcNow.AddSeconds(minutes * 60);
        foreach (var ch in _channels)
        {
            if (!ch.HasControl) continue;
            var cc = GetCfg(ch);
            cc.Mode = FanMode.Manual;
            cc.ManualPwm = 100;
            ch.OutPwm = null;
        }
        _cfg.ActivePreset = "full";
        Kick();
    }

    public void CancelBoost()
    {
        if (!_boostUntil.HasValue) return;
        CancelBoostCore();
        Kick();
    }

    private void CancelBoostCore()
    {
        _boostUntil = null;
        if (_boostSnap != null)
        {
            RestoreChannels(_boostSnap);
            _boostSnap = null;
            _cfg.ActivePreset = _boostPrevPreset;
            foreach (var ch in _channels) { ch.OutPwm = null; ch.HasPending = false; }
        }
    }

    // ---------- 场景自动 ----------

    private bool DetectSceneProcess()
    {
        var tokens = (_cfg.SceneProcs ?? "")
            .Split(new[] { ',', ';', '，', '；', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase))
            .Where(t => t.Length > 0)
            .ToList();
        if (tokens.Count == 0) return false;
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    string n = p.ProcessName;
                    if (tokens.Any(tok => n.Contains(tok, StringComparison.OrdinalIgnoreCase)))
                        return true;
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return false;
    }

    private void EvaluateScene(SensorSnapshot snap, DateTime now)
    {
        // 进程检测每 ~4.5 秒一次即可
        if (_cfg.SceneAuto && (now - _lastProcCheck).TotalSeconds >= 3.0)
        {
            _lastProcCheck = now;
            _procPresent = DetectSceneProcess();
        }
        bool highCpu = snap.CpuLoad.HasValue && snap.CpuLoad.Value >= 85;
        bool highGpu = snap.GpuLoad.HasValue && snap.GpuLoad.Value >= 90;
        if (highCpu || highGpu)
        {
            if (!_highSince.HasValue) _highSince = now;
        }
        else _highSince = null;
        bool sustained = _highSince.HasValue && (now - _highSince.Value).TotalSeconds >= 12;
        bool trigger = _cfg.SceneAuto && (_procPresent || sustained);

        if (trigger) _quietSince = null;
        else if (!_quietSince.HasValue) _quietSince = now;

        if (_sceneActive)
        {
            if (!_cfg.SceneAuto) { ExitScene(); return; }
            if (!trigger && _quietSince.HasValue && (now - _quietSince.Value).TotalSeconds >= 20) ExitScene();
            return;
        }

        if (!trigger) { _sceneSuppressed = false; return; }
        if (_sceneSuppressed || BoostActive || _alarmActive) return;

        // 进入场景：保存现场 → 套用场景预设
        _sceneSnap = CloneChannels();
        _scenePrevPreset = _cfg.ActivePreset;
        _sceneName = _procPresent ? "渲染软件运行中" : "持续高负载";
        ApplyPresetCore(_cfg.ScenePreset);
        _sceneActive = true;
        foreach (var ch in _channels) { ch.OutPwm = null; ch.HasPending = false; }
    }

    private void ExitScene()
    {
        if (!_sceneActive) return;
        _sceneActive = false;
        _sceneName = "";
        if (_sceneSnap != null)
        {
            RestoreChannels(_sceneSnap);
            _sceneSnap = null;
            _cfg.ActivePreset = _scenePrevPreset;
            foreach (var ch in _channels) { ch.OutPwm = null; ch.HasPending = false; }
        }
    }

    /// <summary>用户在自动场景生效期间手动操作，保留用户操作并不再被本次场景覆盖。</summary>
    public void CancelSceneOverride()
    {
        if (_sceneActive)
        {
            _sceneActive = false;
            _sceneName = "";
            _sceneSnap = null;
        }
        if (_cfg.SceneAuto) _sceneSuppressed = true;
    }

    public bool SceneActive => _sceneActive;

    // ---------- 通道快照 ----------

    private Dictionary<string, ChannelConfig> CloneChannels()
    {
        var d = new Dictionary<string, ChannelConfig>();
        foreach (var kv in _cfg.Channels) d[kv.Key] = kv.Value?.Clone() ?? new ChannelConfig();
        return d;
    }

    private void RestoreChannels(Dictionary<string, ChannelConfig> snap)
    {
        foreach (var ch in _channels)
        {
            if (snap.TryGetValue(ch.Id, out var cc) && cc != null)
                _cfg.Channels[ch.Id] = cc.Clone();
        }
    }

    // ---------- 状态文件（供命令行 --status 读取） ----------

    private void WriteStatus(SensorSnapshot s)
    {
        try
        {
            var obj = new
            {
                time = s.Time.ToString("yyyy-MM-dd HH:mm:ss"),
                cpuTemp = s.CpuTemp,
                cpuLoad = s.CpuLoad,
                cpuPower = s.CpuPower,
                gpuTemp = s.GpuTemp,
                gpuHotspot = s.GpuHotspot,
                gpuLoad = s.GpuLoad,
                gpuPower = s.GpuPower,
                alarm = s.AlarmActive,
                scene = s.SceneActive,
                sceneText = s.SceneText,
                boost = s.BoostActive,
                boostRemainingSec = s.BoostRemainingSec,
                preset = s.ActivePreset,
                channels = s.Channels.Select(c => new
                {
                    id = c.Id,
                    name = c.Name,
                    mode = c.Mode.ToString(),
                    rpm = c.Rpm,
                    pwm = c.Pwm,
                    targetPwm = c.TargetPwm,
                    hasFan = c.HasFan
                }).ToArray()
            };
            string json = JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = true });
            string tmp = SettingsStore.StatusPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, SettingsStore.StatusPath, true);
        }
        catch
        {
            // 状态文件写失败不影响主流程
        }
    }

    private void WriteCsv(SensorSnapshot s)
    {
        try
        {
            string day = s.Time.ToString("yyyyMMdd");
            string path = Path.Combine(SettingsStore.LogDir, $"monitor-{day}.csv");
            if (_logWriter == null || _logDay != day)
            {
                _logWriter?.Dispose();
                Directory.CreateDirectory(SettingsStore.LogDir);
                bool isNew = !File.Exists(path);
                _logWriter = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
                _logDay = day;
                if (isNew)
                    _logWriter.WriteLine("time,cpuTemp,cpuLoad,cpuPower,gpuTemp,gpuHotspot,gpuLoad,gpuPower,mbSystem,vrm,pch,memTemp," +
                                         string.Join(",", _channels.Select(c => c.Id.Replace(":", "_") + "_rpm," + c.Id.Replace(":", "_") + "_pwm")));
            }
            var inv = CultureInfo.InvariantCulture;
            var parts = new List<string>
            {
                s.Time.ToString("yyyy-MM-dd HH:mm:ss", inv),
                F(s.CpuTemp), F(s.CpuLoad), F(s.CpuPower),
                F(s.GpuTemp), F(s.GpuHotspot), F(s.GpuLoad), F(s.GpuPower),
                F(s.MbSystemTemp), F(s.VrmTemp), F(s.PchTemp), F(s.MemTemp)
            };
            foreach (var c in _channels)
            {
                parts.Add(F(c.Rpm));
                parts.Add(F(c.Pwm));
            }
            _logWriter.WriteLine(string.Join(",", parts));

            static string F(double? v) => v.HasValue ? v.Value.ToString("0.##", CultureInfo.InvariantCulture) : "";
        }
        catch
        {
            // 日志失败不影响监控
        }
    }

    public void RestoreAllAuto()
    {
        CancelSceneOverride();
        if (_boostUntil.HasValue) { _boostUntil = null; _boostSnap = null; _boostPrevPreset = ""; }
        foreach (var ch in _channels)
        {
            var cc = GetCfg(ch);
            cc.Mode = FanMode.Auto;
            ch.OutPwm = null;
        }
        _cfg.ActivePreset = "";
        Kick();
    }

    public void ApplyPreset(string key)
    {
        CancelSceneOverride();
        if (_boostUntil.HasValue)
        {
            // 手动点预设 = 退出加速，直接应用新预设（不恢复旧快照）
            _boostUntil = null;
            _boostSnap = null;
        }
        ApplyPresetCore(key);
        Kick();
    }

    private void ApplyPresetCore(string key)
    {
        foreach (var ch in _channels)
        {
            if (!ch.HasControl) continue;
            var cc = GetCfg(ch);
            ch.OutPwm = null;
            ch.HasPending = false;
            switch (key)
            {
                case "quiet":
                case "balanced":
                case "performance":
                    cc.Mode = FanMode.Curve;
                    cc.Points = CurvePresets.Get(key);
                    cc.TempSource = TempSources.DefaultFor(ch.Kind);
                    break;
                case "full":
                    cc.Mode = FanMode.Manual;
                    cc.ManualPwm = 100;
                    break;
                case "auto":
                    cc.Mode = FanMode.Auto;
                    break;
            }
        }
        _cfg.ActivePreset = key == "auto" ? "" : key;
    }

    public ChannelConfig GetConfig(string id)
    {
        if (_channelById.TryGetValue(id, out var ch)) return GetCfg(ch);
        return new ChannelConfig();
    }

    public (double Min, double Max) GetRange(string id)
    {
        if (_channelById.TryGetValue(id, out var ch)) return (ch.MinPwm, ch.MaxPwm);
        return (0, 100);
    }

    public bool TryGetChannel(string id, out ChannelView v)
    {
        v = Latest.Channels.FirstOrDefault(c => c.Id == id);
        return v != null;
    }

    public void Dispose()
    {
        _running = false;
        try { _timer?.Dispose(); } catch { }
        lock (_pollLock)
        {
            foreach (var ch in _channels)
            {
                try
                {
                    if (ch.HasControl && ch.Control.ControlMode == ControlMode.Software)
                        ch.Control.SetDefault();
                }
                catch { }
            }
            try { _computer.Close(); } catch { }
            try { _logWriter?.Dispose(); } catch { }
        }
    }
}