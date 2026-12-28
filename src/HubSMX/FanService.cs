using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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
    public double? CpuClockMhz;
    public double? CpuVoltage;
    public double? CpuSocketTemp;
    public double? GpuTemp;
    public double? GpuHotspot;
    public double? GpuLoad;
    public double? GpuPower;
    public double? GpuVoltage;
    public double? GpuClockMhz;
    public double? GpuMemClockMhz;
    public double? GpuVramUsedMb;
    public double? GpuVramTotalMb;
    public double? GpuVramPct;
    public double? MbCpuTemp;
    public double? MbSystemTemp;
    public double? VrmTemp;
    public double? PchTemp;
    public double? MemTemp;
    public double? MemUsedPct;
    public double? MemUsedGB;
    public double? MemTotalGB;
    public double? MemCommitUsedGB;
    public double? MemCommitLimitGB;
    public double? DiskReadBps;
    public double? DiskWriteBps;
    public double? DiskMaxTemp;
    public double? NetUpBps;
    public double? NetDownBps;
    // 当前资源占用最高的进程（按进程名聚合）
    public string TopCpuProcess;
    public string TopMemProcess;
    public string TopDiskReadProcess;
    public string TopDiskWriteProcess;

    public double[] CpuTempHistory;
    public double[] GpuTempHistory;
    /// <summary>约 10 分钟的长走势，用于主面板历史图。</summary>
    public double[] CpuTrend;
    public double[] GpuTrend;
    public double[] CpuPowerTrend;
    public double[] GpuPowerTrend;
    public double[] NetUpTrend;
    public double[] NetDownTrend;
    public double[] DiskReadTrend;
    public double[] DiskWriteTrend;
    public double[] MemTrend;
    public double[] CpuLoadTrend;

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
        public AdlxGpuFan Adlx;
        public ISensor FanSensor;
        public double MinPwm;
        public double MaxPwm;
        public bool HasControl => Control != null || Adlx != null;
        public bool EverHadRpm;
        public bool Touched;              // 本进程是否真的向该通道写过软件占空比
        public int StallPolls;            // 软件控制下连续读到风扇停转的次数
        public DateTime LastSafetyFallback = DateTime.MinValue;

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

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out IO_COUNTERS io);

    private sealed class ProcSample
    {
        public long CpuTicks;
        public ulong Read;
        public ulong Write;
    }

    private readonly Dictionary<int, ProcSample> _prevProc = new();
    private DateTime _procSampleAt = DateTime.MinValue;
    private string _topCpuProcess;
    private string _topMemProcess;
    private string _topDiskReadProcess;
    private string _topDiskWriteProcess;
    private static readonly JsonSerializerOptions StatusJsonOptions = new() { WriteIndented = true };

    private static bool TryReadWindowsMemory(out double physUsedGB, out double physTotalGB,
        out double commitUsedGB, out double commitLimitGB)
    {
        physUsedGB = physTotalGB = commitUsedGB = commitLimitGB = 0;
        try
        {
            var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (!GlobalMemoryStatusEx(ref ms)) return false;
            const double gib = 1024.0 * 1024.0 * 1024.0;
            if (ms.ullTotalPhys > 0)
            {
                physTotalGB = ms.ullTotalPhys / gib;
                physUsedGB = (ms.ullTotalPhys - Math.Min(ms.ullAvailPhys, ms.ullTotalPhys)) / gib;
            }
            if (ms.ullTotalPageFile > 0)
            {
                commitLimitGB = ms.ullTotalPageFile / gib;
                commitUsedGB = (ms.ullTotalPageFile - Math.Min(ms.ullAvailPageFile, ms.ullTotalPageFile)) / gib;
            }
            return physTotalGB > 0 || commitLimitGB > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>采样各进程 CPU / 内存 / 磁盘读写增量，汇总同名进程并取最高者。</summary>
    private void SampleTopProcesses(SensorSnapshot snap, DateTime now)
    {
        try
        {
            double dt = _procSampleAt == DateTime.MinValue ? 0 : (now - _procSampleAt).TotalSeconds;
            var cpu = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var mem = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var read = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var write = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var next = new Dictionary<int, ProcSample>();

            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.Id == 0) continue; // System Idle Process
                    string name = p.ProcessName;
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    long cpuTicks = 0;
                    try { cpuTicks = p.TotalProcessorTime.Ticks; } catch { }
                    long memBytes = 0;
                    try { memBytes = p.PrivateMemorySize64; } catch { }
                    ulong readBytes = 0, writeBytes = 0;
                    try
                    {
                        if (GetProcessIoCounters(p.Handle, out var io))
                        {
                            readBytes = io.ReadTransferCount;
                            writeBytes = io.WriteTransferCount;
                        }
                    }
                    catch { }

                    if (memBytes > 0)
                    {
                        mem.TryGetValue(name, out double mv);
                        mem[name] = mv + memBytes;
                    }

                    if (dt > 0 && _prevProc.TryGetValue(p.Id, out var prev))
                    {
                        double dCpu = Math.Max(0, (cpuTicks - prev.CpuTicks) / 10000000.0);
                        if (dCpu > 0.0001)
                        {
                            cpu.TryGetValue(name, out double cv);
                            cpu[name] = cv + dCpu;
                        }
                        if (readBytes > prev.Read)
                        {
                            double rBps = (readBytes - prev.Read) / dt;
                            read.TryGetValue(name, out double rv);
                            read[name] = rv + rBps;
                        }
                        if (writeBytes > prev.Write)
                        {
                            double wBps = (writeBytes - prev.Write) / dt;
                            write.TryGetValue(name, out double wv);
                            write[name] = wv + wBps;
                        }
                    }

                    next[p.Id] = new ProcSample { CpuTicks = cpuTicks, Read = readBytes, Write = writeBytes };
                }
                catch { }
                finally { p.Dispose(); }
            }

            _prevProc.Clear();
            foreach (var kv in next) _prevProc[kv.Key] = kv.Value;

            static string Top(Dictionary<string, double> map, double min)
            {
                string best = null;
                double bv = min;
                foreach (var kv in map)
                {
                    if (kv.Value > bv) { bv = kv.Value; best = kv.Key; }
                }
                return best;
            }

            _topCpuProcess = Top(cpu, 0.005);
            _topMemProcess = Top(mem, 1);
            _topDiskReadProcess = Top(read, 1024);
            _topDiskWriteProcess = Top(write, 1024);
            snap.TopCpuProcess = _topCpuProcess;
            snap.TopMemProcess = _topMemProcess;
            snap.TopDiskReadProcess = _topDiskReadProcess;
            snap.TopDiskWriteProcess = _topDiskWriteProcess;
            _procSampleAt = now;
        }
        catch { }
    }

    private readonly AppConfig _cfg;
    private readonly Computer _computer;
    private readonly object _pollLock = new();
    private readonly List<Channel> _channels = new();
    private readonly Dictionary<string, Channel> _channelById = new();
    private readonly List<IHardware> _memHws = new();
    private readonly List<IHardware> _storageHws = new();
    private readonly List<IHardware> _netHws = new();
    private IHardware _cpuHw;
    private IHardware _mbHw;
    private IHardware _sioHw;
    private IHardware _gpuHw;
    private AdlxGpuFan _gpuAdlx;
    private IHardware _memTotalHw;

    private readonly List<double> _cpuHist = new();
    private readonly List<double> _gpuHist = new();
    private readonly List<double> _cpuTrend = new();
    private readonly List<double> _gpuTrend = new();
    private readonly List<double> _cpuPowerTrend = new();
    private readonly List<double> _gpuPowerTrend = new();
    private readonly List<double> _netUpTrend = new();
    private readonly List<double> _netDownTrend = new();
    private readonly List<double> _diskReadTrend = new();
    private readonly List<double> _diskWriteTrend = new();
    private readonly List<double> _memTrend = new();
    private readonly List<double> _cpuLoadTrend = new();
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
    public string CpuName { get; private set; } = "CPU";
    public string GpuName { get; private set; } = "GPU";

    /// <summary>系统从睡眠/休眠唤醒后调用：清掉缓存的写入状态并立刻重放当前模式（睡眠常会把主板 PWM 重置回 BIOS 默认）。</summary>
    public void OnSystemResume()
    {
        lock (_pollLock)
        {
            RestoreHardwareDefaults();
            foreach (var ch in _channels)
            {
                ch.LastWritten = null;
                ch.LastWrite = DateTime.MinValue;
                ch.OutPwm = null;
                ch.HasPending = false;
                ch.LastChangeTemp = double.NaN;
                ch.StallPolls = 0;
            }
        }
        Kick();
    }

    /// <summary>
    /// 无条件把所有通道交还 BIOS/驱动默认控制。
    /// 上一次进程如果是被强制结束（没走 Dispose），SuperIO 可能还停在软件模式并保持旧的 0% 占空比；
    /// 新进程的 LHM 状态会显示 Default，不能只靠 ControlMode==Software 判断，必须在启动/唤醒时主动复位。
    /// </summary>
    private void RestoreHardwareDefaults()
    {
        foreach (var ch in _channels)
        {
            try
            {
                if (ch.Adlx != null) ch.Adlx.ReleaseControl();
                else if (ch.Control != null) ch.Control.SetDefault();
            }
            catch { }
            ch.Touched = false;
            ch.LastWritten = null;
            ch.TargetPwm = null;
        }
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
            IsStorageEnabled = true,
            IsNetworkEnabled = true,
            IsPsuEnabled = false,
            IsBatteryEnabled = false
        };
        _computer.Open();
        Discover();
        RestoreHardwareDefaults();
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
                case HardwareType.GpuAmd:
                case HardwareType.GpuIntel:
                    // 多显卡机器（如独显 + 核显）优先选独显，避免被后枚举到的核显覆盖
                    if (_gpuHw == null || GpuPriority(hw.HardwareType) > GpuPriority(_gpuHw.HardwareType))
                        _gpuHw = hw;
                    break;
                case HardwareType.Memory:
                    if (hw.Name != "Virtual Memory" && hw.Name != "Total Memory")
                        _memHws.Add(hw);
                    else if (hw.Name == "Total Memory")
                        _memTotalHw = hw;
                    break;
                case HardwareType.Storage:
                    _storageHws.Add(hw);
                    break;
                case HardwareType.Network:
                    _netHws.Add(hw);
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
            if (_gpuHw.HardwareType == HardwareType.GpuAmd)
            {
                try { _gpuAdlx = AdlxGpuFan.TryCreate(_gpuHw.Name); }
                catch { _gpuAdlx = null; }
            }

            var gcs = _gpuHw.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Control && s.Control != null);
            if (gcs != null || _gpuAdlx != null)
            {
                var ch = new Channel
                {
                    Id = "gpu:0",
                    Name = "GPU Fan",
                    Kind = "gpu",
                    HardwareName = _gpuHw.Name,
                    ControlSensor = gcs,
                    Control = gcs?.Control,
                    Adlx = _gpuAdlx,
                    FanSensor = gcs != null
                        ? _gpuHw.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Fan && s.Name == gcs.Name)
                        : _gpuHw.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Fan),
                    MinPwm = _gpuAdlx != null ? 0 : (gcs != null ? gcs.Control.MinSoftwareValue : 0),
                    MaxPwm = _gpuAdlx != null ? 100 : (gcs != null ? gcs.Control.MaxSoftwareValue : 100)
                };
                AddChannel(ch);
            }
        }

        string cpuName = _cpuHw?.Name ?? "CPU";
        string gpuName = _gpuHw?.Name ?? "GPU";
        CpuName = cpuName;
        GpuName = gpuName;
        HwSummary = $"{cpuName} · {gpuName}";
    }

    private void AddChannel(Channel ch)
    {
        _channels.Add(ch);
        _channelById[ch.Id] = ch;
        GetCfg(ch);
    }

    private static int GpuPriority(HardwareType type)
    {
        switch (type)
        {
            case HardwareType.GpuNvidia:
            case HardwareType.GpuAmd:
                return 2;
            case HardwareType.GpuIntel:
                return 1;
            default:
                return 0;
        }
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
                Mode = FanMode.Curve,
                ManualPwm = Math.Clamp(45, ch.MinPwm, ch.MaxPwm),
                TempSource = TempSources.DefaultFor(ch.Kind),
                Points = CurvePresets.Get("balanced")
            };
            _cfg.Channels[ch.Id] = cc;
        }
        if (cc.Mode == FanMode.Manual)
        {
            // 手动模式已并入曲线模式：把手动占空比迁移成一条恒定曲线
            double p = Math.Clamp(cc.ManualPwm <= 0.001 ? 45 : cc.ManualPwm, 0, 100);
            cc.Mode = FanMode.Curve;
            cc.Points = new List<CurvePoint> { new(30, p), new(95, p) };
        }
        else if (cc.Mode == FanMode.Auto)
        {
            // 面板已移除自动/曲线切换，默认统一走曲线控制
            cc.Mode = FanMode.Curve;
        }
        if (string.IsNullOrEmpty(cc.TempSource) || !TempSources.AllowedForKind(ch.Kind, cc.TempSource))
            cc.TempSource = TempSources.DefaultFor(ch.Kind);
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

    private static double? ReadCpuPackageTemp(IHardware hw)
    {
        if (hw == null) return null;
        // Intel 名称优先，其次兼容 AMD Zen 在 LHM 中的各类封装温度名称
        double? v = ReadAny(hw, SensorType.Temperature,
            "CPU Package", "Core Max", "Core (Tctl/Tdie)", "Core (Tdie)", "Core (Tctl)",
            "CCDs Max (Tdie)", "Core Average", "CCDs Average (Tdie)");
        if (v.HasValue) return v;
        double? max = null;
        foreach (var s in hw.Sensors)
        {
            if (s.SensorType != SensorType.Temperature || !s.Value.HasValue) continue;
            string n = s.Name ?? "";
            if (n.StartsWith("Distance", StringComparison.OrdinalIgnoreCase)) continue;
            double val = s.Value.Value;
            if (val <= 0 || val > 150) continue;
            if (!max.HasValue || val > max.Value) max = val;
        }
        return max;
    }

    private static double? ReadCpuCoreMaxTemp(IHardware hw)
    {
        if (hw == null) return null;
        double? v = ReadAny(hw, SensorType.Temperature, "Core Max", "CCDs Max (Tdie)");
        if (v.HasValue) return v;
        double? max = null;
        foreach (var s in hw.Sensors)
        {
            if (s.SensorType != SensorType.Temperature || !s.Value.HasValue) continue;
            string n = s.Name ?? "";
            bool isCore = n.StartsWith("Core #", StringComparison.OrdinalIgnoreCase)
                || n.StartsWith("CPU Core #", StringComparison.OrdinalIgnoreCase)
                || (n.StartsWith("CCD", StringComparison.OrdinalIgnoreCase)
                    && n.Contains("(Tdie)", StringComparison.OrdinalIgnoreCase)
                    && !n.Contains("Max", StringComparison.OrdinalIgnoreCase)
                    && !n.Contains("Average", StringComparison.OrdinalIgnoreCase));
            if (!isCore) continue;
            double val = s.Value.Value;
            if (val <= 0 || val > 150) continue;
            if (!max.HasValue || val > max.Value) max = val;
        }
        return max;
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
            try { _memTotalHw?.Update(); } catch { }
            foreach (var st in _storageHws)
            {
                try { st.Update(); } catch { }
            }
        }
        foreach (var n in _netHws)
        {
            try { n.Update(); } catch { }
        }

        var snap = new SensorSnapshot { Time = DateTime.Now, Ready = true };

        snap.CpuTemp = ReadCpuPackageTemp(_cpuHw);
        snap.CpuCoreMax = ReadCpuCoreMaxTemp(_cpuHw);
        snap.CpuLoad = ReadAny(_cpuHw, SensorType.Load, "CPU Total");
        snap.CpuPower = ReadAny(_cpuHw, SensorType.Power,
            "CPU Package", "Package", "CPU PPT", "PPT", "Package Power", "Total Power", "Core Power");

        // CPU 最高核心频率（MHz）
        if (_cpuHw != null)
        {
            double? maxClock = null;
            foreach (var clk in _cpuHw.Sensors)
            {
                if (clk.SensorType != SensorType.Clock || !clk.Value.HasValue) continue;
                string n = clk.Name ?? "";
                if (n.StartsWith("P-Core", StringComparison.OrdinalIgnoreCase) ||
                    n.StartsWith("E-Core", StringComparison.OrdinalIgnoreCase) ||
                    n.StartsWith("CPU Core #", StringComparison.OrdinalIgnoreCase) ||
                    n.StartsWith("Core #", StringComparison.OrdinalIgnoreCase))
                {
                    if (!maxClock.HasValue || clk.Value.Value > maxClock.Value) maxClock = clk.Value;
                }
            }
            snap.CpuClockMhz = maxClock;
        }

        snap.GpuTemp = Read(_gpuHw, SensorType.Temperature, "GPU Core");
        snap.GpuHotspot = Read(_gpuHw, SensorType.Temperature, "GPU Hot Spot");
        snap.GpuLoad = Read(_gpuHw, SensorType.Load, "GPU Core");
        snap.GpuPower = ReadAny(_gpuHw, SensorType.Power, "GPU Package", "GPU Power", "GPU PPT", "GPU Board Power");
        double? gpuV = ReadAny(_gpuHw, SensorType.Voltage, "GPU Core Voltage", "GPU Core", "GPU Voltage", "GPU VDDCR_VDD");
        if (!gpuV.HasValue && _gpuHw != null)
        {
            foreach (var vs in _gpuHw.Sensors)
            {
                if (vs.SensorType == SensorType.Voltage && vs.Value.HasValue && vs.Value.Value > 0.1 && vs.Value.Value < 2.5)
                { gpuV = vs.Value; break; }
            }
        }
        snap.GpuVoltage = gpuV;
        snap.GpuClockMhz = Read(_gpuHw, SensorType.Clock, "GPU Core");
        snap.GpuMemClockMhz = Read(_gpuHw, SensorType.Clock, "GPU Memory");
        snap.GpuVramUsedMb = Read(_gpuHw, SensorType.SmallData, "GPU Memory Used");
        snap.GpuVramTotalMb = Read(_gpuHw, SensorType.SmallData, "GPU Memory Total");
        if (snap.GpuVramUsedMb.HasValue && snap.GpuVramTotalMb.HasValue && snap.GpuVramTotalMb.Value > 0)
            snap.GpuVramPct = Math.Clamp(snap.GpuVramUsedMb.Value / snap.GpuVramTotalMb.Value * 100.0, 0, 100);

        snap.MbCpuTemp = ReadAny(_sioHw, SensorType.Temperature, "CPU");
        snap.MbSystemTemp = Read(_sioHw, SensorType.Temperature, "System");
        snap.VrmTemp = ReadAny(_sioHw, SensorType.Temperature, "VRM MOS", "VRM");
        snap.PchTemp = ReadAny(_sioHw, SensorType.Temperature, "PCH", "PCH Core", "PCHCore", "Chipset", "Chipset Core");
        snap.CpuSocketTemp = ReadAny(_sioHw, SensorType.Temperature, "CPU Socket", "CPU Socket 0");
        // CPU 电压优先用 CPU 内部读数，读不到再退回主板 SuperIO 的 Vcore
        double? cpuV = ReadAny(_cpuHw, SensorType.Voltage, "CPU Core", "Core (SVI2 TFN)", "Core Average", "Vcore");
        if (!cpuV.HasValue && _cpuHw != null)
        {
            foreach (var vs in _cpuHw.Sensors)
            {
                if (vs.SensorType == SensorType.Voltage && vs.Value.HasValue && vs.Value.Value > 0.1 && vs.Value.Value < 2.5)
                { cpuV = vs.Value; break; }
            }
        }
        if (!cpuV.HasValue) cpuV = Read(_sioHw, SensorType.Voltage, "Vcore");
        snap.CpuVoltage = cpuV;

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

        if (_memTotalHw != null)
        {
            snap.MemUsedPct = Read(_memTotalHw, SensorType.Load, "Memory");
            snap.MemUsedGB = Read(_memTotalHw, SensorType.Data, "Memory Used");
            double? avail = Read(_memTotalHw, SensorType.Data, "Memory Available");
            if (snap.MemUsedGB.HasValue && avail.HasValue) snap.MemTotalGB = snap.MemUsedGB + avail;
        }
        if (!snap.MemUsedPct.HasValue)
        {
            foreach (var hw in _computer.Hardware)
            {
                if (hw.HardwareType == HardwareType.Memory && hw.Name == "Total Memory")
                {
                    snap.MemUsedPct = Read(hw, SensorType.Load, "Memory");
                    break;
                }
            }
        }

        // 物理内存与提交内存（物理 + 页面文件，对应任务管理器/LiteMonitor 的“已提交”）
        if (TryReadWindowsMemory(out double physUsedGB, out double physTotalGB,
                out double commitUsedGB, out double commitLimitGB))
        {
            if (physTotalGB > 0)
            {
                snap.MemUsedGB = physUsedGB;
                snap.MemTotalGB = physTotalGB;
                snap.MemUsedPct = Math.Clamp(physUsedGB / physTotalGB * 100.0, 0, 100);
            }
            if (commitLimitGB > 0)
            {
                snap.MemCommitUsedGB = commitUsedGB;
                snap.MemCommitLimitGB = commitLimitGB;
            }
        }

        // 磁盘读写速率（字节/秒，汇总物理/逻辑磁盘）与最高盘温
        if (_storageHws.Count > 0)
        {
            double dr = 0, dw = 0;
            bool hasRead = false, hasWrite = false;
            double? maxDiskTemp = null;
            foreach (var st in _storageHws)
            {
                var r = Read(st, SensorType.Throughput, "Read Rate");
                var w = Read(st, SensorType.Throughput, "Write Rate");
                if (r.HasValue) { dr += r.Value; hasRead = true; }
                if (w.HasValue) { dw += w.Value; hasWrite = true; }
                var t = Read(st, SensorType.Temperature, "Composite Temperature");
                if (t.HasValue && (!maxDiskTemp.HasValue || t.Value > maxDiskTemp.Value)) maxDiskTemp = t.Value;
            }
            if (hasRead) snap.DiskReadBps = Math.Max(0, dr);
            if (hasWrite) snap.DiskWriteBps = Math.Max(0, dw);
            snap.DiskMaxTemp = maxDiskTemp;
        }

        // 网络上传/下载速率（字节/秒，汇总活动网卡）
        if (_netHws.Count > 0)
        {
            double up = 0, down = 0;
            bool hasUp = false, hasDown = false;
            foreach (var nh in _netHws)
            {
                var u = Read(nh, SensorType.Throughput, "Upload Speed");
                var d = Read(nh, SensorType.Throughput, "Download Speed");
                if (u.HasValue) { up += u.Value; hasUp = true; }
                if (d.HasValue) { down += d.Value; hasDown = true; }
            }
            if (hasUp) snap.NetUpBps = Math.Max(0, up);
            if (hasDown) snap.NetDownBps = Math.Max(0, down);
        }

        // 进程采样较耗资源（需枚举全部进程并读取句柄），约 2 秒一次即可
        if (_procSampleAt == DateTime.MinValue || (now - _procSampleAt).TotalSeconds >= 1.8)
            SampleTopProcesses(snap, now);
        snap.TopCpuProcess = _topCpuProcess;
        snap.TopMemProcess = _topMemProcess;
        snap.TopDiskReadProcess = _topDiskReadProcess;
        snap.TopDiskWriteProcess = _topDiskWriteProcess;

        snap.TempsByKey["cpu.package"] = snap.CpuTemp;
        snap.TempsByKey["cpu.max"] = snap.CpuCoreMax ?? snap.CpuTemp;
        snap.TempsByKey["gpu.core"] = snap.GpuTemp;
        snap.TempsByKey["gpu.hotspot"] = snap.GpuHotspot;
        snap.TempsByKey["mb.cpu"] = snap.MbCpuTemp;
        snap.TempsByKey["mb.system"] = snap.MbSystemTemp;
        snap.TempsByKey["mb.vrm"] = snap.VrmTemp;
        snap.TempsByKey["mb.pch"] = snap.PchTemp;
        snap.TempsByKey["disk.max"] = snap.DiskMaxTemp;
        snap.TempsByKey["mem.dimm"] = snap.MemTemp;

        // 高温保护判断
        bool hot = false;
        string alarmMsg = "";
        if (_cfg.AlarmEnabled)
        {
            if (snap.CpuTemp.HasValue && snap.CpuTemp.Value >= _cfg.CpuLimit) { hot = true; alarmMsg = $"CPU 已达 {snap.CpuTemp.Value:0}℃"; }
            if (snap.GpuTemp.HasValue && snap.GpuTemp.Value >= _cfg.GpuLimit)
            {
                hot = true;
                alarmMsg = string.IsNullOrEmpty(alarmMsg) ? $"显卡已达 {snap.GpuTemp.Value:0}℃" : alarmMsg + $"、显卡已达 {snap.GpuTemp.Value:0}℃";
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
                    bool sioFan = ch.Adlx == null && ch.Control != null && ch.Kind != "gpu";

                    // 软件控制中却连续读到风扇停转：立即交还主板 BIOS 控制，避免一直压在低占空比上
                    if (sioFan && ch.Touched && ch.EverHadRpm && rpm.HasValue && rpm.Value <= 5)
                    {
                        ch.StallPolls++;
                        if (ch.StallPolls >= 3 && (now - ch.LastSafetyFallback).TotalSeconds >= 15)
                        {
                            try { ch.Control.SetDefault(); } catch { }
                            ch.Touched = false;
                            ch.LastWritten = null;
                            ch.OutPwm = null;
                            ch.HasPending = false;
                            ch.TargetPwm = null;
                            ch.StallPolls = 0;
                            ch.LastSafetyFallback = now;
                            continue;
                        }
                    }
                    else if (rpm.HasValue && rpm.Value > 5)
                    {
                        ch.StallPolls = 0;
                    }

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
                            // 主板通道安全下限：无论手动还是曲线，都不向主板风扇/水泵下发停转指令
                            if (sioFan && target < 30 && !forceAll && !boost) target = Math.Min(100, Math.Max(30, ch.MinPwm));

                            if (ch.Adlx != null)
                            {
                                if (target <= 0.5 && !forceAll && !boost)
                                {
                                    ch.TargetPwm = 0;
                                    ch.LastWritten = null;
                                    if (!ch.Adlx.ReleaseControl() && !string.IsNullOrEmpty(ch.Adlx.LastError))
                                        snap.Error = ch.Adlx.LastError;
                                    ch.LastWrite = now;
                                }
                                else
                                {
                                    double adlxTarget = Math.Clamp(target,
                                        Math.Max(1, ch.Adlx.MinPercent), Math.Max(1, ch.Adlx.MaxPercent));
                                    ch.TargetPwm = adlxTarget;
                                    bool needWrite = !ch.LastWritten.HasValue ||
                                                     Math.Abs(ch.LastWritten.Value - adlxTarget) >= 0.6;
                                    if (needWrite && (DateTime.UtcNow - ch.LastWrite).TotalMilliseconds >= 600)
                                    {
                                        if (ch.Adlx.SetPercent(adlxTarget)) ch.LastWritten = adlxTarget;
                                        else if (!string.IsNullOrEmpty(ch.Adlx.LastError)) snap.Error = ch.Adlx.LastError;
                                        ch.LastWrite = DateTime.UtcNow;
                                    }
                                }
                            }
                            // 显卡 0% 释放控制权，交还驱动才能进入 0-RPM 停转
                            else if (ch.Kind == "gpu" && target <= 0.5 && !forceAll && !boost)
                            {
                                ch.TargetPwm = 0;
                                ch.LastWritten = null;
                                if (ch.Control != null && ch.Control.ControlMode == ControlMode.Software)
                                {
                                    ch.Control.SetDefault();
                                    ch.LastWrite = now;
                                }
                            }
                            else if (ch.Control != null)
                            {
                                target = Math.Clamp(target, ch.MinPwm, ch.MaxPwm);
                                ch.TargetPwm = target;

                                var mode = ch.Control.ControlMode;
                                bool needWrite = mode != ControlMode.Software || !ch.LastWritten.HasValue || Math.Abs(ch.LastWritten.Value - target) >= 0.6;
                                if (needWrite && (mode != ControlMode.Software || (DateTime.UtcNow - ch.LastWrite).TotalMilliseconds >= 600))
                                {
                                    ch.Control.SetSoftware((float)target);
                                    ch.Touched = true;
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
                        if (ch.Adlx != null)
                        {
                            if (!ch.Adlx.ReleaseControl() && !string.IsNullOrEmpty(ch.Adlx.LastError))
                                snap.Error = ch.Adlx.LastError;
                            ch.LastWrite = now;
                        }
                        else if (ch.Control != null && (ch.Touched || ch.Control.ControlMode == ControlMode.Software))
                        {
                            ch.Control.SetDefault();
                            ch.Touched = false;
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

        static void PushTrend(List<double> list, double value, int max)
        {
            list.Add(value);
            while (list.Count > max) list.RemoveAt(0);
        }

        PushTrend(_cpuPowerTrend, snap.CpuPower ?? 0, TrendMax);
        PushTrend(_gpuPowerTrend, snap.GpuPower ?? 0, TrendMax);
        PushTrend(_netUpTrend, snap.NetUpBps ?? 0, TrendMax);
        PushTrend(_netDownTrend, snap.NetDownBps ?? 0, TrendMax);
        PushTrend(_diskReadTrend, snap.DiskReadBps ?? 0, TrendMax);
        PushTrend(_diskWriteTrend, snap.DiskWriteBps ?? 0, TrendMax);
        PushTrend(_memTrend, snap.MemUsedPct ?? 0, TrendMax);
        PushTrend(_cpuLoadTrend, snap.CpuLoad ?? 0, TrendMax);
        snap.CpuTrend = _cpuTrend.ToArray();
        snap.GpuTrend = _gpuTrend.ToArray();
        snap.CpuPowerTrend = _cpuPowerTrend.ToArray();
        snap.GpuPowerTrend = _gpuPowerTrend.ToArray();
        snap.NetUpTrend = _netUpTrend.ToArray();
        snap.NetDownTrend = _netDownTrend.ToArray();
        snap.DiskReadTrend = _diskReadTrend.ToArray();
        snap.DiskWriteTrend = _diskWriteTrend.ToArray();
        snap.MemTrend = _memTrend.ToArray();
        snap.CpuLoadTrend = _cpuLoadTrend.ToArray();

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
            cc.Mode = FanMode.Curve;
            cc.Points = new List<CurvePoint> { new(30, 100), new(95, 100) };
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
                cpuClockMhz = s.CpuClockMhz,
                cpuVoltage = s.CpuVoltage,
                gpuTemp = s.GpuTemp,
                gpuHotspot = s.GpuHotspot,
                gpuLoad = s.GpuLoad,
                gpuPower = s.GpuPower,
                gpuVoltage = s.GpuVoltage,
                gpuClockMhz = s.GpuClockMhz,
                gpuVramUsedMB = s.GpuVramUsedMb,
                gpuVramTotalMB = s.GpuVramTotalMb,
                memUsedPct = s.MemUsedPct,
                memUsedGB = s.MemUsedGB,
                memTotalGB = s.MemTotalGB,
                memCommitUsedGB = s.MemCommitUsedGB,
                memCommitLimitGB = s.MemCommitLimitGB,
                netUpBps = s.NetUpBps,
                netDownBps = s.NetDownBps,
                diskReadBps = s.DiskReadBps,
                diskWriteBps = s.DiskWriteBps,
                diskMaxTemp = s.DiskMaxTemp,
                topCpuProcess = s.TopCpuProcess,
                topMemProcess = s.TopMemProcess,
                topDiskReadProcess = s.TopDiskReadProcess,
                topDiskWriteProcess = s.TopDiskWriteProcess,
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
            string json = JsonSerializer.Serialize(obj, StatusJsonOptions);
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
            string header = "time,cpuTemp,cpuLoad,cpuPower,gpuTemp,gpuHotspot,gpuLoad,gpuPower,mbSystem,vrm,pch,memTemp," +
                            "memUsedGB,memTotalGB,memCommitUsedGB,memCommitLimitGB,cpuVoltage,gpuVoltage," +
                            string.Join(",", _channels.Select(c => c.Id.Replace(":", "_") + "_rpm," + c.Id.Replace(":", "_") + "_pwm"));
            string path = Path.Combine(SettingsStore.LogDir, $"monitor-{day}.csv");
            if (_logWriter == null || _logDay != day)
            {
                _logWriter?.Dispose();
                Directory.CreateDirectory(SettingsStore.LogDir);
                var baseName = $"monitor-{day}";
                for (int i = 1; i <= 99; i++)
                {
                    string candidate = Path.Combine(SettingsStore.LogDir, i == 1 ? baseName + ".csv" : $"{baseName}-{i}.csv");
                    if (!File.Exists(candidate)) { path = candidate; break; }
                    try
                    {
                        using var sr = new StreamReader(new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                        if (sr.ReadLine() == header) { path = candidate; break; }
                    }
                    catch { }
                }
                bool isNew = !File.Exists(path);
                _logWriter = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
                _logDay = day;
                if (isNew)
                    _logWriter.WriteLine(header);
            }
            var inv = CultureInfo.InvariantCulture;
            var parts = new List<string>
            {
                s.Time.ToString("yyyy-MM-dd HH:mm:ss", inv),
                F(s.CpuTemp), F(s.CpuLoad), F(s.CpuPower),
                F(s.GpuTemp), F(s.GpuHotspot), F(s.GpuLoad), F(s.GpuPower),
                F(s.MbSystemTemp), F(s.VrmTemp), F(s.PchTemp), F(s.MemTemp),
                F(s.MemUsedGB), F(s.MemTotalGB), F(s.MemCommitUsedGB), F(s.MemCommitLimitGB),
                F(s.CpuVoltage), F(s.GpuVoltage)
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
            cc.Mode = FanMode.Curve;
            cc.Points = CurvePresets.Get("balanced");
            cc.TempSource = TempSources.DefaultFor(ch.Kind);
            ch.OutPwm = null;
            ResetCurveState(ch.Id);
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
                    cc.Mode = FanMode.Curve;
                    cc.Points = new List<CurvePoint> { new(30, 100), new(95, 100) };
                    break;
                case "auto":
                    cc.Mode = FanMode.Curve;
                    cc.Points = CurvePresets.Get("balanced");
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
                    if (ch.Adlx == null && ch.HasControl && ch.Control != null &&
                        (ch.Touched || ch.Control.ControlMode == ControlMode.Software))
                    {
                        ch.Control.SetDefault();
                        ch.Touched = false;
                    }
                    else if (ch.Adlx != null)
                    {
                        // 退出时把 AMD 显卡风扇交还驱动自动控制
                        ch.Adlx.ReleaseControl();
                    }
                }
                catch { }
            }
            try { _gpuAdlx?.Dispose(); } catch { }
            _gpuAdlx = null;
            try { _computer.Close(); } catch { }
            try { _logWriter?.Dispose(); } catch { }
        }
    }
}