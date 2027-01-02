using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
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
    public double[] RpmHistory;
}

public sealed class SensorSnapshot
{
    public DateTime Time = DateTime.Now;
    public bool Ready;
    public string Error;

    public double? CpuTemp;
    public string CpuTempSource;
    public string CpuTempReason;
    public double? CpuCoreMax;
    public double? CpuLoad;
    public double? CpuPower;
    public double? CpuClockMhz;
    public double? CpuVoltage;
    public double? CpuSocketTemp;
    public double? GpuTemp;
    public string GpuTempSource;
    public string GpuTempReason;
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
    /// <summary>今日累计上传/下载字节数（本地日期零点起，基于活动网卡计数器差分）。</summary>
    public ulong? TodayNetUpBytes;
    public ulong? TodayNetDownBytes;
    /// <summary>蓝牙手环实时心率（BPM），来自标准 BLE 心率广播。</summary>
    public int? HeartRate;
    public string HeartRateDevice;
    public string HeartRateStatus;
    // 当前资源占用最高的进程（按进程名聚合）
    public string TopCpuProcess;
    public string TopGpuProcess;
    public string TopMemProcess;
    public string TopDiskReadProcess;
    public string TopDiskWriteProcess;
    public string TopNetProcess;

    public double[] CpuTempHistory;
    public double[] GpuTempHistory;
    /// <summary>约 10 分钟的长走势，用于主面板历史图。</summary>
    public double[] CpuTrend;
    public double[] GpuTrend;
    public DateTime[] CpuTempTimes;
    public double[] CpuPowerTrend;
    public double[] GpuPowerTrend;
    public DateTime[] CpuPowerTimes;
    public double[] CpuVoltageTrend;
    public double[] GpuVoltageTrend;
    public DateTime[] CpuVoltageTimes;
    public double[] HeartRateTrend;
    public DateTime[] HeartRateTimes;
    public double[] NetUpTrend;
    public double[] NetDownTrend;
    public DateTime[] NetUpTimes;
    public double[] DiskReadTrend;
    public double[] DiskWriteTrend;
    public DateTime[] DiskReadTimes;
    public double[] MemTrend;
    public DateTime[] MemTimes;
    public double[] CpuLoadTrend;
    public double[] GpuLoadTrend;

    public List<ChannelView> Channels = new();
    public Dictionary<string, double?> TempsByKey = new();

        public string ActivePreset;
    
    public bool BoostActive;
    public int BoostRemainingSec;
}

/// <summary>进程活跃度排行项。Value 为百分比/占比，Amount 为辅助量（GB、B/s、W）。</summary>
public sealed class ProcRankEntry
{
    public string Name;
    public double Value;
    public double Amount;
    public double CpuPct;
    public double GpuPct;
}

public sealed class StorageHealthInfo
{
    public string Name;
    public double? TempC;
    public double? LifePct;
    public double? UsedSpacePct;
    public double? FreeGB;
    public double? TotalGB;
    public double? ReadBps;
    public double? WriteBps;
    public int DiskIndex = -1;
    public bool Smart0EKnown;
    public ulong Smart0E;
    public bool HasZeroEError => Smart0EKnown && Smart0E > 0;
}

/// <summary>单次进程采样记录的前五名（只保留 TOP5，按时间窗口滚动聚合）。</summary>
public sealed class ProcRankSample
{
    public DateTime Time;
    public double Dt;
    public List<ProcRankEntry> Cpu = new();
    public List<ProcRankEntry> Gpu = new();
    public List<ProcRankEntry> Mem = new();
    public List<ProcRankEntry> Disk = new();
    public List<ProcRankEntry> Power = new();
    public List<ProcRankEntry> Load = new();
    public List<ProcRankEntry> Net = new();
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

    /// <summary>按时间保留 1 小时以上的走势序列，值和采样时间一一对应，点击曲线可按真实时间回看。</summary>
    private sealed class TrendSeries
    {
        private const int HardCap = 10000;
        internal const int KeepMinutes = 65;
        public readonly List<double> Values = new();
        public readonly List<DateTime> Times = new();

        public void Push(double value, DateTime utcTime)
        {
            Values.Add(value);
            Times.Add(utcTime);
            DateTime cut = utcTime.AddMinutes(-KeepMinutes);
            int drop = 0;
            while (drop < Times.Count && Times[drop] < cut) drop++;
            int capDrop = Values.Count > HardCap ? Values.Count - HardCap : 0;
            int totalDrop = Math.Max(drop, capDrop);
            if (totalDrop > 0)
            {
                Values.RemoveRange(0, totalDrop);
                Times.RemoveRange(0, totalDrop);
            }
        }

        public double[] ValuesSnapshot() => Values.ToArray();
        public DateTime[] TimesSnapshot() => Times.ToArray();

        /// <summary>从磁盘恢复历史点（带时间戳），只保留 KeepMinutes 内并按时间去重排序。</summary>
        public void Restore(DateTime[] times, double[] values, DateTime nowUtc)
        {
            if (times == null || values == null) return;
            int n = Math.Min(times.Length, values.Length);
            var cut = nowUtc.AddMinutes(-KeepMinutes);
            var list = new List<(DateTime T, double V)>();
            for (int i = 0; i < Values.Count && i < Times.Count; i++)
                if (Times[i] >= cut) list.Add((Times[i], Values[i]));
            for (int i = 0; i < n; i++)
            {
                if (times[i] < cut) continue;
                if (double.IsNaN(values[i]) || double.IsInfinity(values[i])) continue;
                list.Add((times[i], values[i]));
            }
            list.Sort((a, b) => a.T.CompareTo(b.T));
            Values.Clear();
            Times.Clear();
            DateTime last = DateTime.MinValue;
            foreach (var p in list)
            {
                if (Times.Count > 0 && p.T <= last)
                {
                    if (p.T == last) Values[Values.Count - 1] = p.V;
                    continue;
                }
                Times.Add(p.T);
                Values.Add(p.V);
                last = p.T;
            }
            if (Values.Count > HardCap)
            {
                int drop = Values.Count - HardCap;
                Values.RemoveRange(0, drop);
                Times.RemoveRange(0, drop);
            }
        }
    }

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

    // ---- PDH：按进程读取 GPU 引擎占用 ----
    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const uint PDH_MORE_DATA = 0x800007D2;

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct PDH_FMT_COUNTERVALUE
    {
        [FieldOffset(0)] public uint CStatus;
        [FieldOffset(8)] public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM
    {
        public IntPtr SzName;
        public PDH_FMT_COUNTERVALUE FmtValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize,
        out uint itemCount, IntPtr buffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCP6ROW
    {
        public ulong LocalAddr0;
        public ulong LocalAddr1;
        public uint LocalScope;
        public uint LocalPort;
        public ulong RemoteAddr0;
        public ulong RemoteAddr1;
        public uint RemoteScope;
        public uint RemotePort;
        public uint State;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TCP_ESTATS_DATA_ROD_V0
    {
        public ulong DataBytesOut;
        public ulong DataSegsOut;
        public ulong DataBytesIn;
        public ulong DataSegsIn;
        public ulong SegsOut;
        public ulong SegsIn;
        public uint SoftErrors;
        public uint SoftErrorReason;
        public uint SndUna;
        public uint SndNxt;
        public uint SndMax;
        public ulong ThruBytesAcked;
        public uint RcvNxt;
        public ulong ThruBytesReceived;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder,
        int ulAf, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll")]
    private static extern uint SetPerTcpConnectionEStats(ref MIB_TCPROW row, int estatsType,
        ref byte rw, uint rwVersion, uint rwSize, uint offset);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetPerTcpConnectionEStats(ref MIB_TCPROW row, int estatsType,
        IntPtr rw, uint rwVersion, uint rwSize, IntPtr ros, uint rosVersion, uint rosSize,
        IntPtr rod, uint rodVersion, uint rodSize);

    [DllImport("iphlpapi.dll")]
    private static extern uint SetPerTcp6ConnectionEStats(ref MIB_TCP6ROW row, int estatsType,
        ref byte rw, uint rwVersion, uint rwSize, uint offset);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetPerTcp6ConnectionEStats(ref MIB_TCP6ROW row, int estatsType,
        IntPtr rw, uint rwVersion, uint rwSize, IntPtr ros, uint rosVersion, uint rosSize,
        IntPtr rod, uint rodVersion, uint rodSize);

    private Dictionary<string, ulong> _tcpPrev = new(StringComparer.OrdinalIgnoreCase);
    private bool _tcpHasBaseline;

    /// <summary>读取当前所有已建立 TCP 连接的累计收发字节（IPv4/IPv6，按连接四元组标识）。</summary>
    private Dictionary<string, (int Pid, ulong Bytes)> ReadTcpConnectionTotals()
    {
        var map = new Dictionary<string, (int Pid, ulong Bytes)>(StringComparer.OrdinalIgnoreCase);
        try { ReadTcp4(map); } catch { }
        try { ReadTcp6(map); } catch { }
        return map;
    }

    private static IntPtr GetTcpTable(int af, int tableClass, out int rowCount, out int rowSize)
    {
        rowCount = 0;
        rowSize = af == 2 ? 24 : 56;
        int size = 0;
        uint r = GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, tableClass, 0);
        if (size <= 0) return IntPtr.Zero;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var buf = Marshal.AllocHGlobal(size);
            r = GetExtendedTcpTable(buf, ref size, false, af, tableClass, 0);
            if (r == 0)
            {
                rowCount = Marshal.ReadInt32(buf);
                return buf;
            }
            Marshal.FreeHGlobal(buf);
            if (r != 122) break; // ERROR_INSUFFICIENT_BUFFER 时用新 size 重试
        }
        return IntPtr.Zero;
    }

    private void ReadTcp4(Dictionary<string, (int Pid, ulong Bytes)> map)
    {
        var buf = GetTcpTable(2, 5, out int count, out int rowSize);
        if (buf == IntPtr.Zero) return;
        int rodSize = Marshal.SizeOf<TCP_ESTATS_DATA_ROD_V0>();
        var rod = Marshal.AllocHGlobal(rodSize);
        try
        {
            for (int i = 0; i < count; i++)
            {
                int off = 4 + i * rowSize;
                uint state = (uint)Marshal.ReadInt32(buf, off);
                if (state != 5) continue; // ESTABLISHED
                var row = new MIB_TCPROW
                {
                    State = state,
                    LocalAddr = (uint)Marshal.ReadInt32(buf, off + 4),
                    LocalPort = (uint)Marshal.ReadInt32(buf, off + 8),
                    RemoteAddr = (uint)Marshal.ReadInt32(buf, off + 12),
                    RemotePort = (uint)Marshal.ReadInt32(buf, off + 16)
                };
                int pid = Marshal.ReadInt32(buf, off + 20);
                if (pid <= 0) continue;
                byte en = 1;
                if (SetPerTcpConnectionEStats(ref row, 1, ref en, 0, 1, 0) != 0) continue;
                uint gr = GetPerTcpConnectionEStats(ref row, 1, IntPtr.Zero, 0, 0, IntPtr.Zero, 0, 0,
                    rod, 0, (uint)rodSize);
                if (gr != 0) continue;
                var data = Marshal.PtrToStructure<TCP_ESTATS_DATA_ROD_V0>(rod);
                ulong bytes = data.DataBytesIn + data.DataBytesOut;
                if (bytes == 0) continue;
                string key = $"4:{row.LocalAddr:X8}:{row.LocalPort:X8}:{row.RemoteAddr:X8}:{row.RemotePort:X8}";
                map[key] = (pid, bytes);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(rod);
            Marshal.FreeHGlobal(buf);
        }
    }

    private void ReadTcp6(Dictionary<string, (int Pid, ulong Bytes)> map)
    {
        var buf = GetTcpTable(23, 5, out int count, out int rowSize);
        if (buf == IntPtr.Zero) return;
        int rodSize = Marshal.SizeOf<TCP_ESTATS_DATA_ROD_V0>();
        var rod = Marshal.AllocHGlobal(rodSize);
        try
        {
            for (int i = 0; i < count; i++)
            {
                int off = 4 + i * rowSize;
                uint state = (uint)Marshal.ReadInt32(buf, off + 48);
                if (state != 5) continue;
                var row = new MIB_TCP6ROW
                {
                    LocalAddr0 = (ulong)Marshal.ReadInt64(buf, off),
                    LocalAddr1 = (ulong)Marshal.ReadInt64(buf, off + 8),
                    LocalScope = (uint)Marshal.ReadInt32(buf, off + 16),
                    LocalPort = (uint)Marshal.ReadInt32(buf, off + 20),
                    RemoteAddr0 = (ulong)Marshal.ReadInt64(buf, off + 24),
                    RemoteAddr1 = (ulong)Marshal.ReadInt64(buf, off + 32),
                    RemoteScope = (uint)Marshal.ReadInt32(buf, off + 40),
                    RemotePort = (uint)Marshal.ReadInt32(buf, off + 44),
                    State = state
                };
                int pid = Marshal.ReadInt32(buf, off + 52);
                if (pid <= 0) continue;
                byte en = 1;
                if (SetPerTcp6ConnectionEStats(ref row, 1, ref en, 0, 1, 0) != 0) continue;
                uint gr = GetPerTcp6ConnectionEStats(ref row, 1, IntPtr.Zero, 0, 0, IntPtr.Zero, 0, 0,
                    rod, 0, (uint)rodSize);
                if (gr != 0) continue;
                var data = Marshal.PtrToStructure<TCP_ESTATS_DATA_ROD_V0>(rod);
                ulong bytes = data.DataBytesIn + data.DataBytesOut;
                if (bytes == 0) continue;
                string key = $"6:{row.LocalAddr0:X16}:{row.LocalAddr1:X16}:{row.LocalPort:X8}:{row.RemoteAddr0:X16}:{row.RemoteAddr1:X16}:{row.RemotePort:X8}";
                map[key] = (pid, bytes);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(rod);
            Marshal.FreeHGlobal(buf);
        }
    }

    private sealed class ProcSample
    {
        public long CpuTicks;
        public ulong Read;
        public ulong Write;
    }

    private readonly Dictionary<int, ProcSample> _prevProc = new();
    private DateTime _procSampleAt = DateTime.MinValue;
    private string _topCpuProcess;
    private string _topGpuProcess;
    private string _topMemProcess;
    private string _topDiskReadProcess;
    private string _topDiskWriteProcess;

    private readonly object _rankLock = new();
    private readonly List<ProcRankSample> _rankHistory = new();
    private const int RankHistoryMinutes = 65;

    private IntPtr _gpuQuery = IntPtr.Zero;
    private IntPtr _gpuCounter = IntPtr.Zero;
    private bool _gpuPdhReady;
    private bool _gpuPdhFailed;
    private bool _gpuPdhPrimed;
    private IntPtr _gpuLoadQuery = IntPtr.Zero;
    private IntPtr _gpuLoadCounter = IntPtr.Zero;
    private bool _gpuLoadPdhReady;
    private bool _gpuLoadPdhFailed;
    private bool _gpuLoadPdhPrimed;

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

    private void EnsureGpuCounter()
    {
        if (_gpuPdhReady || _gpuPdhFailed) return;
        try
        {
            uint st = PdhOpenQueryW(null, IntPtr.Zero, out _gpuQuery);
            if (st != 0)
            {
                _gpuPdhFailed = true;
                return;
            }
            st = PdhAddEnglishCounterW(_gpuQuery, "\\GPU Engine(*)\\Utilization Percentage", IntPtr.Zero, out _gpuCounter);
            if (st != 0)
                st = PdhAddCounterW(_gpuQuery, "\\GPU Engine(*)\\Utilization Percentage", IntPtr.Zero, out _gpuCounter);
            if (st != 0)
            {
                PdhCloseQuery(_gpuQuery);
                _gpuQuery = IntPtr.Zero;
                _gpuPdhFailed = true;
                return;
            }
            _gpuPdhReady = true;
        }
        catch
        {
            _gpuPdhFailed = true;
        }
    }

    private static int ParseGpuPid(string instance)
    {
        if (string.IsNullOrEmpty(instance)) return 0;
        const string key = "pid_";
        int i = instance.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (i < 0) return 0;
        i += key.Length;
        int j = i;
        while (j < instance.Length && char.IsDigit(instance[j])) j++;
        if (j == i) return 0;
        return int.TryParse(instance.AsSpan(i, j - i), out int pid) ? pid : 0;
    }

    /// <summary>读取 Windows GPU Engine 计数器，按 PID 汇总各引擎占用（0–100）。</summary>
    private Dictionary<int, double> ReadGpuByPid()
    {
        var map = new Dictionary<int, double>();
        EnsureGpuCounter();
        if (!_gpuPdhReady) return map;
        if (!_gpuPdhPrimed)
        {
            PdhCollectQueryData(_gpuQuery);
            _gpuPdhPrimed = true;
            return map;
        }
        if (PdhCollectQueryData(_gpuQuery) != 0) return map;

        uint size = 0, count = 0;
        uint st = PdhGetFormattedCounterArrayW(_gpuCounter, PDH_FMT_DOUBLE, ref size, out count, IntPtr.Zero);
        if (st != PDH_MORE_DATA || size == 0) return map;

        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            st = PdhGetFormattedCounterArrayW(_gpuCounter, PDH_FMT_DOUBLE, ref size, out count, buf);
            if (st != 0 || count == 0) return map;
            int stride = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
            for (uint i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(
                    IntPtr.Add(buf, checked((int)(i * (uint)stride))));
                uint cs = item.FmtValue.CStatus;
                if (cs != 0 && cs != 1) continue;
                double val = item.FmtValue.DoubleValue;
                if (double.IsNaN(val) || double.IsInfinity(val) || val <= 0 || val > 1000) continue;
                string inst = item.SzName == IntPtr.Zero ? null : Marshal.PtrToStringUni(item.SzName);
                int pid = ParseGpuPid(inst);
                if (pid <= 0) continue;
                map.TryGetValue(pid, out double cur);
                map[pid] = cur + val;
            }
        }
        catch { }
        finally { Marshal.FreeHGlobal(buf); }
        return map;
    }

    private void EnsureGpuLoadCounter()
    {
        if (_gpuLoadPdhReady || _gpuLoadPdhFailed) return;
        try
        {
            uint st = PdhOpenQueryW(null, IntPtr.Zero, out _gpuLoadQuery);
            if (st != 0)
            {
                _gpuLoadPdhFailed = true;
                return;
            }
            st = PdhAddEnglishCounterW(_gpuLoadQuery, "\\GPU Engine(*)\\Utilization Percentage", IntPtr.Zero, out _gpuLoadCounter);
            if (st != 0)
                st = PdhAddCounterW(_gpuLoadQuery, "\\GPU Engine(*)\\Utilization Percentage", IntPtr.Zero, out _gpuLoadCounter);
            if (st != 0)
            {
                PdhCloseQuery(_gpuLoadQuery);
                _gpuLoadQuery = IntPtr.Zero;
                _gpuLoadPdhFailed = true;
                return;
            }
            _gpuLoadPdhReady = true;
        }
        catch { _gpuLoadPdhFailed = true; }
    }

    private static string ParseGpuEngineKey(string instance)
    {
        if (string.IsNullOrEmpty(instance)) return "";
        int luid = instance.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
        if (luid >= 0) return instance.Substring(luid);
        int p = instance.IndexOf("pid_", StringComparison.OrdinalIgnoreCase);
        if (p >= 0)
        {
            int u = instance.IndexOf('_', p + 4);
            if (u >= 0) return instance.Substring(u + 1);
        }
        return instance;
    }

    /// <summary>LHM 读不到核显/APU 的 GPU 占用时，回退到 Windows GPU Engine 计数器，取最忙引擎的占用（0–100）。</summary>
    private double? ReadGpuOverallLoadFromPdh()
    {
        EnsureGpuLoadCounter();
        if (!_gpuLoadPdhReady) return null;
        if (!_gpuLoadPdhPrimed)
        {
            PdhCollectQueryData(_gpuLoadQuery);
            _gpuLoadPdhPrimed = true;
            return null;
        }
        if (PdhCollectQueryData(_gpuLoadQuery) != 0) return null;

        uint size = 0, count = 0;
        uint st = PdhGetFormattedCounterArrayW(_gpuLoadCounter, PDH_FMT_DOUBLE, ref size, out count, IntPtr.Zero);
        if (st != PDH_MORE_DATA || size == 0) return null;

        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            st = PdhGetFormattedCounterArrayW(_gpuLoadCounter, PDH_FMT_DOUBLE, ref size, out count, buf);
            if (st != 0 || count == 0) return null;
            int stride = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
            var byEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            bool sawAny = false;
            for (uint i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(
                    IntPtr.Add(buf, checked((int)(i * (uint)stride))));
                uint cs = item.FmtValue.CStatus;
                if (cs != 0 && cs != 1) continue;
                double val = item.FmtValue.DoubleValue;
                if (double.IsNaN(val) || double.IsInfinity(val) || val < 0 || val > 1000) continue;
                string inst = item.SzName == IntPtr.Zero ? null : Marshal.PtrToStringUni(item.SzName);
                string key = ParseGpuEngineKey(inst);
                if (key.Length == 0) continue;
                sawAny = true;
                byEngine.TryGetValue(key, out double cur);
                byEngine[key] = cur + Math.Max(0, val);
            }
            if (!sawAny) return null;
            double max = 0;
            foreach (var kv in byEngine)
                if (kv.Value > max) max = kv.Value;
            return Math.Clamp(max, 0, 100);
        }
        catch { return null; }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static List<ProcRankEntry> TopN(Dictionary<string, double> values,
        Dictionary<string, double> amounts, double minValue, int max = 5)
    {
        var list = new List<ProcRankEntry>();
        if (values == null) return list;
        foreach (var kv in values)
        {
            if (double.IsNaN(kv.Value) || double.IsInfinity(kv.Value) || kv.Value < minValue) continue;
            double amt = 0;
            if (amounts != null) amounts.TryGetValue(kv.Key, out amt);
            list.Add(new ProcRankEntry { Name = kv.Key, Value = kv.Value, Amount = amt });
        }
        return list
            .OrderByDescending(e => e.Value)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .ToList();
    }

    /// <summary>采样各进程 CPU / GPU / 内存 / 磁盘读写 / 估算功耗，保留 TOP5 滚动记录。</summary>
    private void SampleTopProcesses(SensorSnapshot snap, DateTime now)
    {
        try
        {
            double dt = _procSampleAt == DateTime.MinValue ? 0 : (now - _procSampleAt).TotalSeconds;
            if (dt > 5) dt = 5; // 休眠/长暂停后不拉低平均值
            var cpuSec = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var memBytesMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var readMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var writeMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var next = new Dictionary<int, ProcSample>();
            var pidNames = new Dictionary<int, string>();

            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.Id == 0) continue; // System Idle Process
                    string name = p.ProcessName;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    pidNames[p.Id] = name;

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
                        memBytesMap.TryGetValue(name, out double mv);
                        memBytesMap[name] = mv + memBytes;
                    }

                    if (dt > 0 && _prevProc.TryGetValue(p.Id, out var prev))
                    {
                        double dCpu = Math.Max(0, (cpuTicks - prev.CpuTicks) / 10000000.0);
                        if (dCpu > 0.0001)
                        {
                            cpuSec.TryGetValue(name, out double cv);
                            cpuSec[name] = cv + dCpu;
                        }
                        if (readBytes > prev.Read)
                        {
                            double rBps = (readBytes - prev.Read) / dt;
                            readMap.TryGetValue(name, out double rv);
                            readMap[name] = rv + rBps;
                        }
                        if (writeBytes > prev.Write)
                        {
                            double wBps = (writeBytes - prev.Write) / dt;
                            writeMap.TryGetValue(name, out double wv);
                            writeMap[name] = wv + wBps;
                        }
                    }

                    next[p.Id] = new ProcSample { CpuTicks = cpuTicks, Read = readBytes, Write = writeBytes };
                }
                catch { }
                finally { p.Dispose(); }
            }

            _prevProc.Clear();
            foreach (var kv in next) _prevProc[kv.Key] = kv.Value;

            // CPU：换算成占系统总 CPU 的百分比（与任务管理器口径一致）
            int cores = Math.Max(1, Environment.ProcessorCount);
            var cpuPct = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (dt > 0)
            {
                foreach (var kv in cpuSec)
                    cpuPct[kv.Key] = Math.Clamp(kv.Value / dt / cores * 100.0, 0, 100);
            }

            // GPU：按 PID 汇总引擎占用，再按进程名聚合
            var gpuPct = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var gpuByPid = ReadGpuByPid();
            foreach (var kv in gpuByPid)
            {
                if (!pidNames.TryGetValue(kv.Key, out string pname)) continue;
                gpuPct.TryGetValue(pname, out double gv);
                gpuPct[pname] = Math.Min(100, gv + Math.Min(100, kv.Value));
            }

            // 内存：占物理内存百分比
            double totalMemBytes = Math.Max(1, (snap.MemTotalGB ?? 0) * 1024.0 * 1024.0 * 1024.0);
            var memPct = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var memGb = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in memBytesMap)
            {
                memPct[kv.Key] = Math.Clamp(kv.Value / totalMemBytes * 100.0, 0, 100);
                memGb[kv.Key] = kv.Value / (1024.0 * 1024.0 * 1024.0);
            }

            // 磁盘：进程读写速率，占比按所有进程合计吞吐计算
            var diskBps = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in readMap) diskBps[kv.Key] = kv.Value;
            foreach (var kv in writeMap)
            {
                diskBps.TryGetValue(kv.Key, out double dv);
                diskBps[kv.Key] = dv + kv.Value;
            }
            double totalDiskBps = diskBps.Values.Sum();
            var diskPct = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var diskBpsFiltered = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in diskBps)
            {
                if (kv.Value < 512) continue;
                diskPct[kv.Key] = totalDiskBps > 0 ? kv.Value / totalDiskBps * 100.0 : 0;
                diskBpsFiltered[kv.Key] = kv.Value;
            }

            // 网络：基于 TCP ESTATS 的按连接累计字节差分，按进程聚合；UDP/QUIC 暂不计入。
            var tcpNow = ReadTcpConnectionTotals();
            var netBps = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            double netTotalBps = 0;
            if (_tcpHasBaseline && dt > 0)
            {
                foreach (var kv in tcpNow)
                {
                    _tcpPrev.TryGetValue(kv.Key, out ulong prev);
                    ulong delta = kv.Value.Bytes >= prev ? kv.Value.Bytes - prev : kv.Value.Bytes;
                    if (delta == 0) continue;
                    double bps = delta / dt;
                    netTotalBps += bps;
                    if (pidNames.TryGetValue(kv.Value.Pid, out string pname))
                    {
                        netBps.TryGetValue(pname, out double nv);
                        netBps[pname] = nv + bps;
                    }
                }
            }
            _tcpPrev.Clear();
            foreach (var kv in tcpNow) _tcpPrev[kv.Key] = kv.Value.Bytes;
            _tcpHasBaseline = true;
            var netPct = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var netBpsFiltered = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in netBps)
            {
                if (kv.Value < 512) continue;
                netPct[kv.Key] = netTotalBps > 0 ? kv.Value / netTotalBps * 100.0 : 0;
                netBpsFiltered[kv.Key] = kv.Value;
            }

            // 功率：用 CPU/GPU 占比对处理器与显卡实时功耗做估算
            double cpuW = snap.CpuPower ?? 0;
            double gpuW = snap.GpuPower ?? 0;
            double totalW = cpuW + gpuW;
            var powerPct = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var powerW = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (totalW > 0)
            {
                var names = new HashSet<string>(cpuPct.Keys, StringComparer.OrdinalIgnoreCase);
                foreach (var k in gpuPct.Keys) names.Add(k);
                foreach (var name in names)
                {
                    cpuPct.TryGetValue(name, out double cp);
                    gpuPct.TryGetValue(name, out double gp);
                    double est = cpuW * (cp / 100.0) + gpuW * (gp / 100.0);
                    if (est <= 0) continue;
                    powerW[name] = est;
                    powerPct[name] = Math.Clamp(est / totalW * 100.0, 0, 100);
                }
            }

            var topCpu = TopN(cpuPct, null, 0.05);
            var topGpu = TopN(gpuPct, null, 0.05);
            var topMem = TopN(memPct, memGb, 0.05);
            var topDisk = TopN(diskPct, diskBpsFiltered, 0.05);
            var topPower = TopN(powerPct, powerW, 0.05);
            var topNet = TopN(netPct, netBpsFiltered, 0.05);

            // 温度页：按进程的 CPU/GPU 峰值负载排序，同时保留两路明细供提示框显示。
            var loadPct = new Dictionary<string, (double Cpu, double Gpu)>(StringComparer.OrdinalIgnoreCase);
            var loadNames = new HashSet<string>(cpuPct.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var k in gpuPct.Keys) loadNames.Add(k);
            foreach (var name in loadNames)
            {
                cpuPct.TryGetValue(name, out double cp);
                gpuPct.TryGetValue(name, out double gp);
                if (Math.Max(cp, gp) < 0.05) continue;
                loadPct[name] = (cp, gp);
            }
            var topLoad = loadPct
                .Select(kv => new ProcRankEntry
                {
                    Name = kv.Key,
                    Value = Math.Max(kv.Value.Cpu, kv.Value.Gpu),
                    CpuPct = kv.Value.Cpu,
                    GpuPct = kv.Value.Gpu
                })
                .OrderByDescending(e => e.Value)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .Take(5)
                .ToList();

            _topCpuProcess = topCpu.FirstOrDefault()?.Name;
            _topGpuProcess = topGpu.FirstOrDefault()?.Name;
            _topMemProcess = topMem.FirstOrDefault()?.Name;
            snap.TopNetProcess = topNet.FirstOrDefault()?.Name;

            // 读取/写入当前第一名仍按各自方向统计（用于状态文件兼容）
            static string TopOne(Dictionary<string, double> map, double min)
            {
                string best = null;
                double bv = min;
                foreach (var kv in map)
                    if (kv.Value > bv) { bv = kv.Value; best = kv.Key; }
                return best;
            }
            _topDiskReadProcess = TopOne(readMap, 1024);
            _topDiskWriteProcess = TopOne(writeMap, 1024);

            snap.TopCpuProcess = _topCpuProcess;
            snap.TopGpuProcess = _topGpuProcess;
            snap.TopMemProcess = _topMemProcess;
            snap.TopDiskReadProcess = _topDiskReadProcess;
            snap.TopDiskWriteProcess = _topDiskWriteProcess;

            if (dt > 0)
            {
                var rank = new ProcRankSample
                {
                    Time = now,
                    Dt = dt,
                    Cpu = topCpu,
                    Gpu = topGpu,
                    Mem = topMem,
                    Disk = topDisk,
                    Power = topPower,
                    Load = topLoad,
                    Net = topNet
                };
                lock (_rankLock)
                {
                    _rankHistory.Add(rank);
                    var cut = now.AddMinutes(-RankHistoryMinutes);
                    int drop = 0;
                    while (drop < _rankHistory.Count && _rankHistory[drop].Time < cut) drop++;
                    if (drop > 0) _rankHistory.RemoveRange(0, drop);
                }
            }
            _procSampleAt = now;
        }
        catch { }
    }

    /// <summary>按所选时间窗口汇总 TOP5 排行的平均占用/占比。</summary>
    public List<ProcRankEntry> GetProcessRanking(string metric, int minutes)
    {
        int mins = minutes <= 10 ? 10 : minutes <= 30 ? 30 : 60;
        var since = DateTime.UtcNow.AddMinutes(-mins);
        var acc = new Dictionary<string, (double Value, double Amount, double Cpu, double Gpu)>(StringComparer.OrdinalIgnoreCase);
        double elapsed = 0;
        lock (_rankLock)
        {
            for (int i = _rankHistory.Count - 1; i >= 0; i--)
            {
                var smp = _rankHistory[i];
                if (smp.Time < since) break;
                var list = metric switch
                {
                    "cpu" => smp.Cpu,
                    "gpu" => smp.Gpu,
                    "mem" => smp.Mem,
                    "disk" => smp.Disk,
                    "power" => smp.Power,
                    "net" => smp.Net,
                    "load" or "temp" => smp.Load,
                    _ => null
                };
                if (list == null) continue;
                elapsed += smp.Dt;
                foreach (var e in list)
                {
                    if (string.IsNullOrEmpty(e.Name)) continue;
                    acc.TryGetValue(e.Name, out var cur);
                    acc[e.Name] = (cur.Value + e.Value * smp.Dt, cur.Amount + e.Amount * smp.Dt,
                        cur.Cpu + e.CpuPct * smp.Dt, cur.Gpu + e.GpuPct * smp.Dt);
                }
            }
        }
        if (elapsed <= 0.2) return new List<ProcRankEntry>();
        var res = new List<ProcRankEntry>();
        foreach (var kv in acc)
        {
            double v = kv.Value.Value / elapsed;
            double a = kv.Value.Amount / elapsed;
            if ((metric == "cpu" || metric == "gpu" || metric == "mem" || metric == "power" || metric == "load" || metric == "temp") && v < 0.05) continue;
            if (metric == "disk" && a < 512) continue;
            if (metric == "net" && a < 512) continue;
            res.Add(new ProcRankEntry
            {
                Name = kv.Key,
                Value = v,
                Amount = a,
                CpuPct = kv.Value.Cpu / elapsed,
                GpuPct = kv.Value.Gpu / elapsed
            });
        }
        return res
            .OrderByDescending(e => e.Value)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();
    }

    /// <summary>返回最近一次采样的 TOP5（实时性能排行卡片使用）。</summary>
    public List<ProcRankEntry> GetLatestProcessRanking(string metric)
    {
        lock (_rankLock)
        {
            if (_rankHistory.Count == 0) return new List<ProcRankEntry>();
            var smp = _rankHistory[_rankHistory.Count - 1];
            var list = metric switch
            {
                "cpu" => smp.Cpu,
                "gpu" => smp.Gpu,
                "mem" => smp.Mem,
                "disk" => smp.Disk,
                "power" => smp.Power,
                "net" => smp.Net,
                "load" or "temp" => smp.Load,
                _ => null
            };
            if (list == null) return new List<ProcRankEntry>();
            return list.Where(e => e != null && !string.IsNullOrEmpty(e.Name))
                .Select(e => new ProcRankEntry
                {
                    Name = e.Name, Value = e.Value, Amount = e.Amount, CpuPct = e.CpuPct, GpuPct = e.GpuPct
                }).Take(5).ToList();
        }
    }

    public string MotherboardName => _mbHw?.Name ?? "";

    public List<string> GetGpuNames()
    {
        var res = new List<string>();
        foreach (var g in _gpuHws) if (!string.IsNullOrWhiteSpace(g.Name) && !res.Contains(g.Name)) res.Add(g.Name);
        if (!string.IsNullOrWhiteSpace(_gpuHw?.Name) && !res.Contains(_gpuHw.Name)) res.Insert(0, _gpuHw.Name);
        return res;
    }

    /// <summary>各块物理存储器的温度、寿命、容量与读写速度（磁盘健康卡片使用）。</summary>
    public List<StorageHealthInfo> GetStorageHealth()
    {
        var res = new List<StorageHealthInfo>();
        lock (_pollLock)
        {
            foreach (var st in _storageHws)
            {
                try
                {
                    double? temp = ReadAny(st, SensorType.Temperature, "Composite Temperature");
                    if (!temp.HasValue)
                    {
                        double? maxT = null;
                        foreach (var s in st.Sensors)
                        {
                            if (s.SensorType != SensorType.Temperature || !s.Value.HasValue) continue;
                            double v = s.Value.Value;
                            if (v <= 0 || v > 95) continue; // 排除 Warning/Critical 阈值类温度
                            if (!maxT.HasValue || v > maxT.Value) maxT = v;
                        }
                        temp = maxT;
                    }
                    double? life = Read(st, SensorType.Level, "Life");
                    if (!life.HasValue)
                    {
                        double? usedLife = Read(st, SensorType.Level, "Percentage Used");
                        if (usedLife.HasValue) life = Math.Clamp(100 - usedLife.Value, 0, 100);
                    }
                    int diskIdx = -1;
                    try
                    {
                        string ident = st.Identifier?.ToString() ?? "";
                        int slash = ident.LastIndexOfAny(new[] { '/', '\\' });
                        if (slash >= 0 && slash < ident.Length - 1)
                            int.TryParse(ident.Substring(slash + 1), out diskIdx);
                    }
                    catch { }
                    bool zeroEKnown = false;
                    ulong zeroE = 0;
                    if (diskIdx >= 0) zeroEKnown = StorageSmartReader.TryReadZeroE(diskIdx, out zeroE);
                    res.Add(new StorageHealthInfo
                    {
                        Name = st.Name,
                        TempC = temp,
                        LifePct = life,
                        UsedSpacePct = Read(st, SensorType.Load, "Used Space"),
                        FreeGB = Read(st, SensorType.Data, "Free Space"),
                        TotalGB = Read(st, SensorType.Data, "Total Space"),
                        ReadBps = Read(st, SensorType.Throughput, "Read Rate"),
                        WriteBps = Read(st, SensorType.Throughput, "Write Rate"),
                        DiskIndex = diskIdx,
                        Smart0EKnown = zeroEKnown,
                        Smart0E = zeroE
                    });
                }
                catch { }
            }
        }
        return res;
    }

    /// <summary>返回距离指定 UTC 时刻最近一次采样的 TOP5（用于点击走势图回看当时进程）。</summary>
    public List<ProcRankEntry> GetProcessRankingAt(string metric, DateTime utcCenter)
    {
        ProcRankSample best = null;
        double bestDiff = double.MaxValue;
        lock (_rankLock)
        {
            foreach (var smp in _rankHistory)
            {
                double diff = Math.Abs((smp.Time - utcCenter).TotalSeconds);
                if (diff < bestDiff) { bestDiff = diff; best = smp; }
            }
        }
        if (best == null || bestDiff > 8) return new List<ProcRankEntry>();
        var list = metric switch
        {
            "cpu" => best.Cpu,
            "gpu" => best.Gpu,
            "mem" => best.Mem,
            "disk" => best.Disk,
            "power" => best.Power,
            "net" => best.Net,
            "load" or "temp" => best.Load,
            _ => null
        };
        if (list == null) return new List<ProcRankEntry>();
        return list
            .Where(e => e != null && !string.IsNullOrEmpty(e.Name))
            .Select(e => new ProcRankEntry
            {
                Name = e.Name,
                Value = e.Value,
                Amount = e.Amount,
                CpuPct = e.CpuPct,
                GpuPct = e.GpuPct
            })
            .Take(5)
            .ToList();
    }

    private readonly AppConfig _cfg;
    private readonly BleHeartRateService _bandHeartRate = new();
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
    private int _gpuPrimaryScore = -1;
    private readonly List<IHardware> _mbSubHws = new();
    private readonly List<IHardware> _gpuHws = new();
    private AdlxGpuFan _gpuAdlx;
    private IHardware _memTotalHw;
    private string _lastCpuTempSource = "";
    private string _lastGpuTempSource = "";
    private string _lastCpuTempReason = "";
    private string _lastGpuTempReason = "";

    public string CpuTempSourceInfo => _lastCpuTempSource;
    public string GpuTempSourceInfo => _lastGpuTempSource;
    public string CpuTempReasonInfo => _lastCpuTempReason;
    public string GpuTempReasonInfo => _lastGpuTempReason;
    public IReadOnlyList<IHardware> GpuHardwareList => _gpuHws;

    private readonly List<double> _cpuHist = new();
    private readonly List<double> _gpuHist = new();
    private readonly TrendSeries _cpuTrend = new();
    private readonly TrendSeries _gpuTrend = new();
    private readonly TrendSeries _cpuPowerTrend = new();
    private readonly TrendSeries _gpuPowerTrend = new();
    private readonly TrendSeries _cpuVoltageTrend = new();
    private readonly TrendSeries _gpuVoltageTrend = new();
    private readonly TrendSeries _heartRateTrend = new();
    private readonly TrendSeries _netUpTrend = new();
    private readonly TrendSeries _netDownTrend = new();
    private readonly TrendSeries _diskReadTrend = new();
    private readonly TrendSeries _diskWriteTrend = new();
    private readonly TrendSeries _memTrend = new();
    private readonly TrendSeries _cpuLoadTrend = new();
    private DateTime _lastTrendSaveUtc = DateTime.MinValue;
    private DateTime _lastRankSaveUtc = DateTime.MinValue;
    private Timer _timer;
    private volatile bool _running;
    private int _tick;
    
    // 加速（Boost 限时）
    private Dictionary<string, ChannelConfig> _boostSnap;
    private string _boostPrevPreset = "";
    private DateTime? _boostUntil;

    public event Action<SensorSnapshot> SnapshotReady;
    public SensorSnapshot Latest { get; private set; } = new();
    public string HwSummary { get; private set; } = "";
    public string CpuName { get; private set; } = "CPU";
    public string GpuName { get; private set; } = "GPU";

    /// <summary>供“生成诊断报告”使用：输出当前采样状态、全部 LHM 硬件/传感器树及温度回退探测结果。</summary>
    public string BuildHardwareTreeDump()
    {
        var sb = new StringBuilder();
        lock (_pollLock)
        {
            var s = Latest;
            sb.AppendLine("== 采样摘要 ==");
            sb.AppendLine($"CPU 温度: {(s?.CpuTemp.HasValue == true ? $"{s.CpuTemp.Value:0.0} ℃" : "--")} | 来源: {_lastCpuTempSource} | 说明: {_lastCpuTempReason}");
            sb.AppendLine($"GPU 温度: {(s?.GpuTemp.HasValue == true ? $"{s.GpuTemp.Value:0.0} ℃" : "--")} | 来源: {_lastGpuTempSource} | 说明: {_lastGpuTempReason}");
            sb.AppendLine($"CPU 核心最高温: {(s?.CpuCoreMax.HasValue == true ? $"{s.CpuCoreMax.Value:0.0} ℃" : "--")} | GPU 热点: {(s?.GpuHotspot.HasValue == true ? $"{s.GpuHotspot.Value:0.0} ℃" : "--")}");
            sb.AppendLine($"Latest.Error: {s?.Error ?? "(无)"}");
            sb.AppendLine($"主显卡(_gpuHw): {(_gpuHw == null ? "(无)" : $"[{_gpuHw.HardwareType}] {_gpuHw.Name} | 分类={(IsIntegratedGpu(_gpuHw) ? "核显" : "独显")} | 评分={_gpuPrimaryScore}")}");
            sb.AppendLine($"LHM 枚举 GPU 数量: {_gpuHws.Count}");
            foreach (var g in _gpuHws)
            {
                double? gt = ReadGpuTempFromHw(g);
                double? gl = ReadGpuLoadFromHw(g);
                double? gp = ReadAny(g, SensorType.Power, "GPU Package", "GPU Power", "GPU PPT", "GPU Board Power");
                sb.AppendLine($"  - [{g.HardwareType}] {g.Name} | 分类={(IsIntegratedGpu(g) ? "核显" : "独显")} | 温度={(gt.HasValue ? $"{gt.Value:0.0} ℃" : "--")} | 负载={(gl.HasValue ? $"{gl.Value:0}%" : "--")} | 功耗={(gp.HasValue ? $"{gp.Value:0.0}W" : "--")}");
            }
            sb.AppendLine($"主板: {(_mbHw?.Name ?? "(无)")} | SuperIO/控制: {(_sioHw?.Name ?? "(无)")} | 主板子硬件数: {_mbSubHws.Count}");
            sb.AppendLine();

            sb.AppendLine("== LibreHardwareMonitor 硬件树 ==");
            try
            {
                foreach (var hw in _computer.Hardware)
                    DumpHardwareTree(sb, hw, 0);
            }
            catch (Exception ex)
            {
                sb.AppendLine("枚举硬件树异常: " + ex);
            }
            sb.AppendLine();

            sb.AppendLine("== 温度回退探测 ==");
            var acpi = AcpiThermalReader.Probe(true);
            sb.AppendLine($"ACPI 温区: {(acpi.TempC.HasValue ? $"{acpi.TempC.Value:0.0} ℃" : "--")} | {acpi.Detail}");
            var nv = NvidiaSmiFallback.Probe(true);
            sb.AppendLine($"nvidia-smi: {(nv.TempC.HasValue ? $"{nv.TempC.Value:0.0} ℃" : "--")} | {nv.Detail}");
        }
        return sb.ToString();
    }

    private static void DumpHardwareTree(StringBuilder sb, IHardware hw, int depth)
    {
        string pad = new string(' ', depth * 2);
        try
        {
            sb.AppendLine($"{pad}[{hw.HardwareType}] {hw.Name} | Identifier={hw.Identifier}");
            try { hw.Update(); } catch (Exception ex) { sb.AppendLine($"{pad}  Update 异常: {ex.GetType().Name}: {ex.Message}"); }
            try
            {
                foreach (var sensor in hw.Sensors)
                {
                    string val = sensor.Value.HasValue ? sensor.Value.Value.ToString("0.###", CultureInfo.InvariantCulture) : "null";
                    string extra = "";
                    if (sensor.SensorType == SensorType.Control && sensor.Control != null)
                    {
                        try { extra = $" | ControlMode={sensor.Control.ControlMode} Min={sensor.Control.MinSoftwareValue} Max={sensor.Control.MaxSoftwareValue}"; }
                        catch { }
                    }
                    sb.AppendLine($"{pad}  Sensor [{sensor.SensorType}] {sensor.Name} = {val}{extra}");
                }
            }
            catch (Exception ex) { sb.AppendLine($"{pad}  读取传感器异常: {ex.GetType().Name}: {ex.Message}"); }
            foreach (var sub in hw.SubHardware)
                DumpHardwareTree(sb, sub, depth + 1);
        }
        catch (Exception ex)
        {
            sb.AppendLine($"{pad}读取硬件异常: {ex.GetType().Name}: {ex.Message}");
        }
    }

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
        RestoreHistoryFromDisk();
        try
        {
            _bandHeartRate.SetDeviceFilter(cfg?.BandDeviceFilter ?? "");
            _bandHeartRate.Start();
        }
        catch { }
        _running = true;
        _timer = new Timer(_ => PollSafe(), null, 200, Timeout.Infinite);
    }

    private IEnumerable<KeyValuePair<string, TrendSeries>> AllTrendSeries()
    {
        yield return new KeyValuePair<string, TrendSeries>("cpu_temp", _cpuTrend);
        yield return new KeyValuePair<string, TrendSeries>("gpu_temp", _gpuTrend);
        yield return new KeyValuePair<string, TrendSeries>("cpu_power", _cpuPowerTrend);
        yield return new KeyValuePair<string, TrendSeries>("gpu_power", _gpuPowerTrend);
        yield return new KeyValuePair<string, TrendSeries>("cpu_voltage", _cpuVoltageTrend);
        yield return new KeyValuePair<string, TrendSeries>("gpu_voltage", _gpuVoltageTrend);
        yield return new KeyValuePair<string, TrendSeries>("heart", _heartRateTrend);
        yield return new KeyValuePair<string, TrendSeries>("net_up", _netUpTrend);
        yield return new KeyValuePair<string, TrendSeries>("net_down", _netDownTrend);
        yield return new KeyValuePair<string, TrendSeries>("disk_read", _diskReadTrend);
        yield return new KeyValuePair<string, TrendSeries>("disk_write", _diskWriteTrend);
        yield return new KeyValuePair<string, TrendSeries>("mem", _memTrend);
        yield return new KeyValuePair<string, TrendSeries>("cpu_load", _cpuLoadTrend);
    }

    /// <summary>重启/热更新后接续落盘的走势曲线与 Top5 排行历史。</summary>
    private void RestoreHistoryFromDisk()
    {
        try
        {
            var now = DateTime.UtcNow;
            var trends = TrendHistoryStore.Load(now, TrendSeries.KeepMinutes);
            if (trends.Count > 0)
            {
                foreach (var kv in AllTrendSeries())
                    if (trends.TryGetValue(kv.Key, out var d)) kv.Value.Restore(d.Times, d.Values, now);
                _cpuHist.Clear();
                for (int i = Math.Max(0, _cpuTrend.Values.Count - 90); i < _cpuTrend.Values.Count; i++) _cpuHist.Add(_cpuTrend.Values[i]);
                _gpuHist.Clear();
                for (int i = Math.Max(0, _gpuTrend.Values.Count - 90); i < _gpuTrend.Values.Count; i++) _gpuHist.Add(_gpuTrend.Values[i]);
            }
            var ranks = RankHistoryStore.Load(now, RankHistoryMinutes);
            if (ranks.Count > 0)
            {
                lock (_rankLock)
                {
                    _rankHistory.Clear();
                    _rankHistory.AddRange(ranks);
                }
            }
        }
        catch { }
    }

    private void SaveTrendHistoryIfDue(DateTime nowUtc, bool force = false)
    {
        if (!force && _lastTrendSaveUtc != DateTime.MinValue && (nowUtc - _lastTrendSaveUtc).TotalSeconds < 15) return;
        _lastTrendSaveUtc = nowUtc;
        try
        {
            var data = new Dictionary<string, (DateTime[] Times, double[] Values)>();
            foreach (var kv in AllTrendSeries())
                data[kv.Key] = (kv.Value.TimesSnapshot(), kv.Value.ValuesSnapshot());
            TrendHistoryStore.Save(data);
        }
        catch { }
    }

    private void SaveRankHistoryIfDue(DateTime nowUtc, bool force = false)
    {
        if (!force && _lastRankSaveUtc != DateTime.MinValue && (nowUtc - _lastRankSaveUtc).TotalSeconds < 15) return;
        _lastRankSaveUtc = nowUtc;
        try
        {
            List<ProcRankSample> copy;
            lock (_rankLock) copy = new List<ProcRankSample>(_rankHistory);
            if (copy.Count > 0) RankHistoryStore.Save(copy);
        }
        catch { }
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

    /// <summary>保存手环筛选关键字后重连（留空自动识别小米手环）。</summary>
    public void SetBandFilter(string filter)
    {
        try { _bandHeartRate.SetDeviceFilter(filter); } catch { }
        Kick();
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
                    // 保留全部显卡（核显 + 独显）：
                    // 混合输出/显卡直连时都优先独显；独显无传感器时再回退核显，避免 AMD 核显+RX/RTX 被误当成主显卡
                    if (!_gpuHws.Contains(hw)) _gpuHws.Add(hw);
                    try { hw.Update(); } catch { }
                    int score = GpuSelectionScore(hw);
                    if (_gpuHw == null || score > _gpuPrimaryScore)
                    {
                        _gpuHw = hw;
                        _gpuPrimaryScore = score;
                    }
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
                if (!_mbSubHws.Contains(sub)) _mbSubHws.Add(sub);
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

    private static int GpuSelectionScore(IHardware g)
    {
        if (g == null) return -1;
        int score = IsIntegratedGpu(g) ? 10 : 100;
        switch (g.HardwareType)
        {
            case HardwareType.GpuNvidia: score += 3; break;
            case HardwareType.GpuAmd: score += 2; break;
            case HardwareType.GpuIntel: score += 1; break;
        }
        try
        {
            if (ReadGpuTempFromHw(g).HasValue) score += 2;
            if (ReadGpuLoadFromHw(g).HasValue) score += 2;
            if (ReadAny(g, SensorType.Power, "GPU Package", "GPU Power", "GPU PPT", "GPU Board Power").HasValue) score += 1;
            if (Read(g, SensorType.Clock, "GPU Core").HasValue) score += 1;
        }
        catch { }
        return score;
    }

    private List<IHardware> OrderedGpuHws()
    {
        var list = new List<IHardware>();
        if (_gpuHw != null) list.Add(_gpuHw);
        foreach (var g in _gpuHws.OrderByDescending(GpuSelectionScore))
            if (!list.Contains(g)) list.Add(g);
        return list;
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

    public const string GlobalScope = "global";

    private ChannelConfig EnsureGlobalConfig()
    {
        _cfg.GlobalConfig ??= new ChannelConfig();
        var g = _cfg.GlobalConfig;
        g.Mode = FanMode.Curve;
        if (g.Points == null || g.Points.Count < 2) g.Points = GetPresetPoints("low", GlobalScope);
        if (g.TempSource != TempSources.GlobalKey) g.TempSource = TempSources.GlobalKey;
        return g;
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
                Points = GetPresetPoints("low", ch.Id)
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
        if (cc.Points == null || cc.Points.Count < 2) cc.Points = GetPresetPoints("low", ch.Id);
        return cc;
    }

    private ChannelConfig EffectiveCfg(Channel ch, ChannelConfig cc)
    {
        if (!_cfg.GlobalControl && !_cfg.FanSmoothProtect) return cc;
        ChannelConfig eff = cc.Clone();
        if (_cfg.GlobalControl)
        {
            var g = EnsureGlobalConfig();
            eff.Mode = FanMode.Curve;
            eff.Points = g.Points;
            eff.TempSource = TempSources.GlobalKey;
        }
        if (_cfg.FanSmoothProtect)
        {
            // 防抖保护：3℃回差 + 2s 响应 + 停转后 30% 起转，避免风扇随温度抖动频繁忽快忽慢
            if (eff.Hysteresis < 3) eff.Hysteresis = 3;
            if (eff.ResponseSec < 2) eff.ResponseSec = 2;
            if (eff.StartPct < 30) eff.StartPct = 30;
            if (eff.StepPct <= 0.5 || eff.StepPct > 15) eff.StepPct = 15;
        }
        return eff;
    }

    private static List<CurvePoint> ClonePreset(IReadOnlyList<CurvePoint> src)
        => CurveMath.Normalize(src).Select(p => new CurvePoint(p.T, p.P)).ToList();

    /// <summary>读取预设曲线：按风扇通道或全局作用域优先读用户保存的自定义曲线，其次旧版共享预设，最后内置默认。</summary>
    public List<CurvePoint> GetPresetPoints(string key, string scope = "")
    {
        string k = CurvePresets.NormalizeKey(key);
        if (string.IsNullOrEmpty(k)) k = "low";
        if (string.Equals(scope, GlobalScope, StringComparison.OrdinalIgnoreCase))
        {
            if (_cfg.GlobalPresets != null && _cfg.GlobalPresets.TryGetValue(k, out var savedG) && savedG != null && savedG.Count >= 2)
                return ClonePreset(savedG);
        }
        else if (!string.IsNullOrEmpty(scope))
        {
            if (_cfg.ChannelPresets != null && _cfg.ChannelPresets.TryGetValue(scope, out var map) &&
                map != null && map.TryGetValue(k, out var savedC) && savedC != null && savedC.Count >= 2)
                return ClonePreset(savedC);
        }
        // 旧版全局预设作为升级迁移的初始值，保证老配置升级后曲线不变
        if (_cfg.FanPresets != null && _cfg.FanPresets.TryGetValue(k, out var saved) && saved != null && saved.Count >= 2)
            return ClonePreset(saved);
        return CurvePresets.Get(k);
    }

    /// <summary>读取指定范围当前选中的预设键；没有记录时回退旧版 ActivePreset。</summary>
    public string GetActivePreset(string scope)
    {
        if (string.Equals(scope, GlobalScope, StringComparison.OrdinalIgnoreCase))
        {
            if (_cfg.ActiveGlobalPreset != null) return CurvePresets.NormalizeKey(_cfg.ActiveGlobalPreset);
            return CurvePresets.NormalizeKey(_cfg.ActivePreset);
        }
        if (!string.IsNullOrEmpty(scope) && _cfg.ActiveChannelPresets != null &&
            _cfg.ActiveChannelPresets.TryGetValue(scope, out var key))
            return CurvePresets.NormalizeKey(key);
        return CurvePresets.NormalizeKey(_cfg.ActivePreset);
    }

    /// <summary>把曲线保存为某个风扇通道自己的预设，只应用到该风扇。</summary>
    public void SaveChannelPreset(string channelId, string key, IReadOnlyList<CurvePoint> points)
    {
        string k = CurvePresets.NormalizeKey(key);
        if (string.IsNullOrEmpty(k) || string.IsNullOrEmpty(channelId) ||
            !_channelById.ContainsKey(channelId) || points == null || points.Count < 2) return;
        var pts = ClonePreset(points);
        _cfg.ChannelPresets ??= new Dictionary<string, Dictionary<string, List<CurvePoint>>>();
        if (!_cfg.ChannelPresets.TryGetValue(channelId, out var map) || map == null)
        {
            map = new Dictionary<string, List<CurvePoint>>();
            _cfg.ChannelPresets[channelId] = map;
        }
        map[k] = pts;
        ApplyChannelPresetCore(channelId, k);
        Kick();
    }

    /// <summary>把当前曲线保存为全局预设，并应用到所有可控风扇。</summary>
    public void SaveGlobalPreset(string key, IReadOnlyList<CurvePoint> points)
    {
        string k = CurvePresets.NormalizeKey(key);
        if (string.IsNullOrEmpty(k) || points == null || points.Count < 2) return;
        var pts = ClonePreset(points);
        _cfg.GlobalPresets ??= new Dictionary<string, List<CurvePoint>>();
        _cfg.GlobalPresets[k] = pts;
        var g = EnsureGlobalConfig();
        g.Points = pts.Select(p => new CurvePoint(p.T, p.P)).ToList();
        g.TempSource = TempSources.GlobalKey;
        g.Mode = FanMode.Curve;
        _cfg.GlobalControl = true;
        _cfg.ActiveGlobalPreset = k;
        foreach (var ch in _channels) ResetCurveStateCore(ch);
        Kick();
    }

    /// <summary>兼容旧调用：保存为旧版共享预设。</summary>
    public void SavePreset(string key, IReadOnlyList<CurvePoint> points)
    {
        string k = CurvePresets.NormalizeKey(key);
        if (string.IsNullOrEmpty(k) || points == null || points.Count < 2) return;
        _cfg.FanPresets ??= new Dictionary<string, List<CurvePoint>>();
        _cfg.FanPresets[k] = ClonePreset(points);
        ApplyPresetCore(k);
        Kick();
    }

    public void ResetPresets()
    {
        _cfg.FanPresets?.Clear();
        _cfg.ChannelPresets?.Clear();
        _cfg.GlobalPresets?.Clear();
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

    /// <summary>CPU 温度：LHM CPU → 主板/EC/SuperIO → ACPI 温区；可通过设置限定来源。</summary>
    private double? ReadCpuTemperature(out string source, out string reason)
    {
        source = "";
        reason = "";
        string mode = string.IsNullOrWhiteSpace(_cfg?.CpuTempSource) ? "auto" : _cfg.CpuTempSource.Trim().ToLowerInvariant();
        bool allowHw = mode != "acpi";
        bool allowAcpi = mode != "lhm";

        if (allowHw)
        {
            double? v = ReadCpuPackageTemp(_cpuHw);
            if (v.HasValue && v.Value > 0 && v.Value < 150)
            {
                source = "LHM · CPU";
                return v;
            }

            var boardCandidates = new List<IHardware>();
            if (_sioHw != null) boardCandidates.Add(_sioHw);
            foreach (var sub in _mbSubHws)
                if (!boardCandidates.Contains(sub)) boardCandidates.Add(sub);
            if (_mbHw != null) boardCandidates.Add(_mbHw);
            foreach (var bh in boardCandidates)
            {
                double? bv = ReadAny(bh, SensorType.Temperature,
                    "CPU", "CPU Package", "CPU Temperature", "CPU Temp", "CPU Die", "CPU Core", "Tctl", "Tdie");
                if (bv.HasValue && bv.Value > 0 && bv.Value < 150)
                {
                    source = $"主板/EC · {bh.Name}";
                    return bv;
                }
            }
            reason = _cpuHw == null
                ? "LHM 未枚举到 CPU 硬件"
                : "LHM CPU 与主板/EC 均没有有效温度读数";
        }

        if (allowAcpi)
        {
            var r = AcpiThermalReader.Probe(false);
            if (r.TempC.HasValue)
            {
                source = "ACPI 温区";
                return r.TempC;
            }
            string d = "ACPI 温区不可用：" + r.Detail;
            reason = string.IsNullOrEmpty(reason) ? d : reason + "；" + d;
        }
        if (string.IsNullOrEmpty(source)) source = "无";
        return null;
    }

    /// <summary>显卡温度：枚举全部 GPU，独显优先失败后回退核显，再尝试 NVIDIA 驱动 nvidia-smi 回退。</summary>
    private double? ReadGpuTemperature(out string source, out string reason)
    {
        source = "";
        reason = "";
        string mode = string.IsNullOrWhiteSpace(_cfg?.GpuTempSource) ? "auto" : _cfg.GpuTempSource.Trim().ToLowerInvariant();
        var orderedAll = OrderedGpuHws();
        var discrete = orderedAll.Where(IsDiscreteGpu).ToList();
        var integrated = orderedAll.Where(IsIntegratedGpu).ToList();
        bool anyNvidia = orderedAll.Any(g => g.HardwareType == HardwareType.GpuNvidia);
        string fbReason = "";
        string lastSource = "";

        double? TryHw(IHardware g)
        {
            double? v = ReadGpuTempFromHw(g);
            if (v.HasValue)
                lastSource = $"{(IsIntegratedGpu(g) ? "核显" : "独显")} · {g.Name}";
            return v;
        }

        double? TryNvidiaFallback()
        {
            var fb = NvidiaSmiFallback.Query(false);
            if (fb.TempC.HasValue)
            {
                lastSource = "NVIDIA 驱动回退（nvidia-smi）";
                return fb.TempC;
            }
            if (!string.IsNullOrEmpty(fb.Detail)) fbReason = "nvidia-smi：" + fb.Detail;
            return null;
        }

        double? TryIgpuSharedTemp()
        {
            if (integrated.Count == 0 || orderedAll.Any(IsDiscreteGpu)) return null;
            return ReadCpuPackageTemp();
        }

        if (mode == "igpu")
        {
            foreach (var g in integrated)
            {
                double? v = TryHw(g);
                if (v.HasValue) { source = lastSource; return v; }
            }
            double? shared = TryIgpuSharedTemp();
            if (shared.HasValue)
            {
                source = "核显 · 共享 CPU 封装温度";
                reason = "核显没有独立温度传感器，使用 CPU 封装温度近似";
                return shared;
            }
            source = "无";
            reason = integrated.Count == 0 ? "未检测到核显" : "核显没有有效温度读数";
            return null;
        }

        if (mode == "dgpu")
        {
            foreach (var g in discrete)
            {
                double? v = TryHw(g);
                if (v.HasValue) { source = lastSource; return v; }
            }
            // 直连/混合输出下 LHM 偶尔枚举不到 NVIDIA 驱动传感器，先走 nvidia-smi，不要退回核显
            var nv = TryNvidiaFallback();
            if (nv.HasValue) { source = lastSource; return nv; }
            source = "无";
            reason = (discrete.Count == 0 && !anyNvidia ? "未检测到独显" : "独显没有有效温度读数")
                + (string.IsNullOrEmpty(fbReason) ? "" : "；" + fbReason);
            return null;
        }

        // auto：独显 → NVIDIA 驱动回退 → 核显。防止直连/混合本误拿核显温度当独显温度
        foreach (var g in discrete)
        {
            double? v = TryHw(g);
            if (v.HasValue) { source = lastSource; return v; }
        }
        if (anyNvidia || orderedAll.Count == 0)
        {
            var nv = TryNvidiaFallback();
            if (nv.HasValue) { source = lastSource; return nv; }
        }
        foreach (var g in integrated)
        {
            double? v = TryHw(g);
            if (v.HasValue) { source = lastSource; return v; }
        }
        double? igpuShared = TryIgpuSharedTemp();
        if (igpuShared.HasValue)
        {
            source = "核显 · 共享 CPU 封装温度";
            reason = "核显没有独立温度传感器，使用 CPU 封装温度近似";
            return igpuShared;
        }

        source = "无";
        string baseReason = orderedAll.Count == 0
            ? "LHM 未枚举到任何 GPU"
            : "显卡传感器没有有效温度读数";
        reason = string.IsNullOrEmpty(fbReason) ? baseReason : baseReason + "；" + fbReason;
        return null;
    }

    private double? ReadGpuMetric(SensorType type, params string[] names)
    {
        foreach (var g in OrderedGpuHws())
        {
            var v = ReadAny(g, type, names);
            if (v.HasValue) return v;
        }
        return null;
    }

    private double? ReadGpuVoltage()
    {
        foreach (var g in OrderedGpuHws())
        {
            double? v = ReadAny(g, SensorType.Voltage, "GPU Core Voltage", "GPU Core", "GPU Voltage", "GPU VDDCR_VDD");
            if (v.HasValue && v.Value > 0.1 && v.Value < 2.5) return v;
            foreach (var vs in g.Sensors)
            {
                if (vs.SensorType == SensorType.Voltage && vs.Value.HasValue && vs.Value.Value > 0.1 && vs.Value.Value < 2.5)
                    return vs.Value;
            }
        }
        return null;
    }

    private double? ReadGpuLoad()
    {
        foreach (var g in OrderedGpuHws())
        {
            double? v = ReadGpuLoadFromHw(g);
            if (v.HasValue) return v;
        }
        return ReadGpuOverallLoadFromPdh();
    }

    /// <summary>优先读 "GPU Core"；Intel/AMD 核显在 LHM 里常按 D3D 引擎分别暴露占用，取最忙引擎。</summary>
    private static double? ReadGpuLoadFromHw(IHardware hw)
    {
        if (hw == null) return null;
        double? named = ReadAny(hw, SensorType.Load, "GPU Core", "GPU Load", "GPU Core Load");
        if (named.HasValue && named.Value >= 0 && named.Value <= 100) return named.Value;
        double? max = null;
        foreach (var s in hw.Sensors)
        {
            if (s.SensorType != SensorType.Load || !s.Value.HasValue) continue;
            string n = s.Name ?? "";
            if (!n.StartsWith("D3D", StringComparison.OrdinalIgnoreCase)) continue;
            double val = s.Value.Value;
            if (val < 0 || val > 100) continue;
            if (!max.HasValue || val > max.Value) max = val;
        }
        return max;
    }

    private double? ReadCpuPackageTemp()
    {
        if (_cpuHw == null) return null;
        double? v = ReadAny(_cpuHw, SensorType.Temperature,
            "CPU Package", "Core Max", "CPU Core Max", "Core Average", "CCDs Max (Tdie)");
        if (v.HasValue && v.Value > 0 && v.Value < 150) return v.Value;
        double? max = null;
        foreach (var s in _cpuHw.Sensors)
        {
            if (s.SensorType != SensorType.Temperature || !s.Value.HasValue) continue;
            string n = s.Name ?? "";
            if (n.StartsWith("Distance", StringComparison.OrdinalIgnoreCase)) continue;
            double val = s.Value.Value;
            if (val <= 0 || val >= 150) continue;
            if (!max.HasValue || val > max.Value) max = val;
        }
        return max;
    }

    private (double? UsedMb, double? TotalMb) ReadGpuVram()
    {
        double? firstUsed = null, firstTotal = null;
        foreach (var g in OrderedGpuHws())
        {
            var used = ReadAny(g, SensorType.SmallData, "GPU Memory Used", "D3D Shared Memory Used");
            var total = ReadAny(g, SensorType.SmallData, "GPU Memory Total", "D3D Shared Memory Total");
            if (used.HasValue && total.HasValue) return (used, total);
            if (firstUsed == null && used.HasValue) firstUsed = used;
            if (firstTotal == null && total.HasValue) firstTotal = total;
        }
        return (firstUsed, firstTotal);
    }

    private static double? ReadGpuTempFromHw(IHardware hw)
    {
        if (hw == null) return null;
        double? v = ReadAny(hw, SensorType.Temperature,
            "GPU Core", "GPU Temperature", "GPU Temp", "GPU Hotspot", "GPU Hot Spot");
        if (v.HasValue && v.Value > 0 && v.Value < 150) return v;
        double? max = null;
        foreach (var s in hw.Sensors)
        {
            if (s.SensorType != SensorType.Temperature || !s.Value.HasValue) continue;
            string n = s.Name ?? "";
            if (n.StartsWith("Distance", StringComparison.OrdinalIgnoreCase)) continue;
            double val = s.Value.Value;
            if (val <= 0 || val >= 150) continue;
            if (!max.HasValue || val > max.Value) max = val;
        }
        return max;
    }

    private static bool IsIntegratedGpu(IHardware g)
    {
        if (g == null) return false;
        return IsIntegratedGpuName(g.HardwareType, g.Name);
    }

    private static bool IsIntegratedGpuName(HardwareType type, string name)
    {
        string n = (name ?? "").ToLowerInvariant();
        if (type == HardwareType.GpuIntel)
            return !(n.Contains("arc a") || n.Contains("arc b") || n.Contains("arc pro")
                || n.Contains("arc(tm) a") || n.Contains("arc(tm) b") || n.Contains("arc(tm) pro"));
        if (type == HardwareType.GpuAmd)
            return !(n.Contains("radeon rx") || n.Contains("radeon(tm) rx") || n.Contains("radeon pro")
                || n.Contains("radeon pro w") || n.Contains("firepro") || n.Contains("navi")
                || n.Contains("rx 5") || n.Contains("rx 6") || n.Contains("rx 7") || n.Contains("rx 8")
                || n.Contains("rx 9") || n.Contains("radeon vii"));
        return false; // NVIDIA 全部按独显
    }

    private static bool IsDiscreteGpu(IHardware g) => !IsIntegratedGpu(g);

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
                LogUtil.WriteErrorDedup("sensor", ex.Message);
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
                foreach (var sub in _mbHw.SubHardware)
                {
                    if (!_mbSubHws.Contains(sub)) _mbSubHws.Add(sub);
                    sub.Update();
                }
            }
        }
        catch { }
        foreach (var gh in _gpuHws)
        {
            try { gh.Update(); } catch { }
        }
        if (_gpuHws.Count == 0)
        {
            try { _gpuHw?.Update(); } catch { }
        }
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
        snap.HeartRate = _bandHeartRate.Bpm;
        snap.HeartRateDevice = _bandHeartRate.DeviceName;
        snap.HeartRateStatus = _bandHeartRate.Status;

        snap.CpuTemp = ReadCpuTemperature(out _lastCpuTempSource, out _lastCpuTempReason);
        snap.CpuTempSource = _lastCpuTempSource;
        snap.CpuTempReason = _lastCpuTempReason;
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

        snap.GpuTemp = ReadGpuTemperature(out _lastGpuTempSource, out _lastGpuTempReason);
        snap.GpuTempSource = _lastGpuTempSource;
        snap.GpuTempReason = _lastGpuTempReason;
        // 多显卡/显卡直连：各项指标按“独显优先”逐项回退，避免主显卡没有某项传感器时整项变成 --
        snap.GpuHotspot = ReadGpuMetric(SensorType.Temperature, "GPU Hot Spot", "GPU Hotspot");
        snap.GpuLoad = ReadGpuLoad();
        snap.GpuPower = ReadGpuMetric(SensorType.Power, "GPU Package", "GPU Power", "GPU PPT", "GPU Board Power");
        snap.GpuVoltage = ReadGpuVoltage();
        snap.GpuClockMhz = ReadGpuMetric(SensorType.Clock, "GPU Core");
        snap.GpuMemClockMhz = ReadGpuMetric(SensorType.Clock, "GPU Memory");
        var gpuVram = ReadGpuVram();
        snap.GpuVramUsedMb = gpuVram.UsedMb;
        snap.GpuVramTotalMb = gpuVram.TotalMb;

        bool hasNvidiaGpu = _gpuHw?.HardwareType == HardwareType.GpuNvidia
            || _gpuHws.Any(g => g.HardwareType == HardwareType.GpuNvidia);
        if (hasNvidiaGpu && (!snap.GpuLoad.HasValue || !snap.GpuPower.HasValue || !snap.GpuClockMhz.HasValue
            || !snap.GpuVramUsedMb.HasValue || !snap.GpuVramTotalMb.HasValue))
        {
            var nv = NvidiaSmiFallback.Query(false);
            if (!snap.GpuLoad.HasValue && nv.LoadPct.HasValue) snap.GpuLoad = nv.LoadPct;
            if (!snap.GpuPower.HasValue && nv.PowerW.HasValue) snap.GpuPower = nv.PowerW;
            if (!snap.GpuClockMhz.HasValue && nv.ClockMhz.HasValue) snap.GpuClockMhz = nv.ClockMhz;
            if (!snap.GpuVramUsedMb.HasValue && nv.VramUsedMb.HasValue) snap.GpuVramUsedMb = nv.VramUsedMb;
            if (!snap.GpuVramTotalMb.HasValue && nv.VramTotalMb.HasValue) snap.GpuVramTotalMb = nv.VramTotalMb;
        }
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
        try
        {
            if (DailyNetTracker.Sample(out ulong dayUp, out ulong dayDown))
            {
                snap.TodayNetUpBytes = dayUp;
                snap.TodayNetDownBytes = dayDown;
            }
        }
        catch { }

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
        double? globalMaxT = snap.CpuTemp.HasValue && snap.GpuTemp.HasValue
            ? Math.Max(snap.CpuTemp.Value, snap.GpuTemp.Value)
            : snap.CpuTemp ?? snap.GpuTemp;
        snap.TempsByKey[TempSources.GlobalKey] = globalMaxT;
        snap.TempsByKey["mb.cpu"] = snap.MbCpuTemp;
        snap.TempsByKey["mb.system"] = snap.MbSystemTemp;
        snap.TempsByKey["mb.vrm"] = snap.VrmTemp;
        snap.TempsByKey["mb.pch"] = snap.PchTemp;
        snap.TempsByKey["disk.max"] = snap.DiskMaxTemp;
        snap.TempsByKey["mem.dimm"] = snap.MemTemp;

        
        // 加速到期自动恢复
        if (_boostUntil.HasValue && now >= _boostUntil.Value) CancelBoostCore();

        bool forceAll = false;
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
                var eff = EffectiveCfg(ch, cc);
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

                    bool wantSoftware = forceAll || boost || eff.Mode != FanMode.Auto;
                    if (eff.Mode == FanMode.Auto && !forceAll && !boost) ch.OutPwm = null;
                    if (wantSoftware)
                    {
                        double? rawTarget;
                        if (forceAll) rawTarget = 100;
                        else if (boost) rawTarget = 100;
                        else if (eff.Mode == FanMode.Manual)
                        {
                            rawTarget = eff.ManualPwm;
                            ch.OutPwm = null;
                        }
                        else
                        {
                            double? t = eff.TempSource != null && snap.TempsByKey.TryGetValue(eff.TempSource, out var tv) ? tv : null;
                            rawTarget = t.HasValue ? TunedCurve(ch, eff, t.Value, now) : ch.MinPwm;
                        }

                        if (rawTarget.HasValue)
                        {
                            double want = rawTarget.Value;
                            double low = Math.Max(ch.MinPwm, Math.Max(0, Math.Min(100, eff.MinPct)));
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
        
        // 历史曲线（按真实时间保留 1 小时以上，点击时用采样时间对应排行）
        if (snap.CpuTemp.HasValue)
        {
            _cpuHist.Add(snap.CpuTemp.Value);
            while (_cpuHist.Count > 90) _cpuHist.RemoveAt(0);
            _cpuTrend.Push(snap.CpuTemp.Value, now);
        }
        if (snap.GpuTemp.HasValue)
        {
            _gpuHist.Add(snap.GpuTemp.Value);
            while (_gpuHist.Count > 90) _gpuHist.RemoveAt(0);
            _gpuTrend.Push(snap.GpuTemp.Value, now);
        }
        snap.CpuTempHistory = _cpuHist.ToArray();
        snap.GpuTempHistory = _gpuHist.ToArray();

        _cpuPowerTrend.Push(snap.CpuPower ?? 0, now);
        _gpuPowerTrend.Push(snap.GpuPower ?? 0, now);
        if (snap.CpuVoltage.HasValue) _cpuVoltageTrend.Push(snap.CpuVoltage.Value, now);
        if (snap.GpuVoltage.HasValue) _gpuVoltageTrend.Push(snap.GpuVoltage.Value, now);
        if (snap.HeartRate.HasValue) _heartRateTrend.Push(snap.HeartRate.Value, now);
        _netUpTrend.Push(snap.NetUpBps ?? 0, now);
        _netDownTrend.Push(snap.NetDownBps ?? 0, now);
        _diskReadTrend.Push(snap.DiskReadBps ?? 0, now);
        _diskWriteTrend.Push(snap.DiskWriteBps ?? 0, now);
        _memTrend.Push(snap.MemUsedPct ?? 0, now);
        _cpuLoadTrend.Push(snap.CpuLoad ?? 0, now);

        snap.CpuTrend = _cpuTrend.ValuesSnapshot();
        snap.GpuTrend = _gpuTrend.ValuesSnapshot();
        snap.CpuTempTimes = _cpuTrend.TimesSnapshot();
        snap.CpuPowerTrend = _cpuPowerTrend.ValuesSnapshot();
        snap.GpuPowerTrend = _gpuPowerTrend.ValuesSnapshot();
        snap.CpuPowerTimes = _cpuPowerTrend.TimesSnapshot();
        snap.CpuVoltageTrend = _cpuVoltageTrend.ValuesSnapshot();
        snap.GpuVoltageTrend = _gpuVoltageTrend.ValuesSnapshot();
        snap.CpuVoltageTimes = _cpuVoltageTrend.TimesSnapshot();
        snap.HeartRateTrend = _heartRateTrend.ValuesSnapshot();
        snap.HeartRateTimes = _heartRateTrend.TimesSnapshot();
        snap.NetUpTrend = _netUpTrend.ValuesSnapshot();
        snap.NetDownTrend = _netDownTrend.ValuesSnapshot();
        snap.NetUpTimes = _netUpTrend.TimesSnapshot();
        snap.DiskReadTrend = _diskReadTrend.ValuesSnapshot();
        snap.DiskWriteTrend = _diskWriteTrend.ValuesSnapshot();
        snap.DiskReadTimes = _diskReadTrend.TimesSnapshot();
        snap.MemTrend = _memTrend.ValuesSnapshot();
        snap.MemTimes = _memTrend.TimesSnapshot();
        snap.CpuLoadTrend = _cpuLoadTrend.ValuesSnapshot();

        // 曲线与 Top5 排行历史定期落盘（带时间戳），重启/热更新后可接续
        SaveTrendHistoryIfDue(now);
        SaveRankHistoryIfDue(now);

        // 通道视图
        foreach (var ch in _channels)
        {
            var cc = GetCfg(ch);
            var eff = EffectiveCfg(ch, cc);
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
                Mode = eff.Mode,
                TempSource = eff.TempSource,
                TargetPwm = ch.TargetPwm,
                RpmHistory = ch.RpmHistory.ToArray()
            });
        }

        snap.ActivePreset = _cfg.ActivePreset;
                snap.BoostActive = boost;
        snap.BoostRemainingSec = BoostRemainingSec;

        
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

    private static void ResetCurveStateCore(Channel ch)
    {
        if (ch == null) return;
        ch.OutPwm = null;
        ch.HasPending = false;
        ch.LastChangeTemp = double.NaN;
    }

    public void ResetCurveState(string id)
    {
        if (string.Equals(id, GlobalScope, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var c in _channels) ResetCurveStateCore(c);
            return;
        }
        if (_channelById.TryGetValue(id, out var ch)) ResetCurveStateCore(ch);
    }

    public void SetGlobalControl(bool on)
    {
        _cfg.GlobalControl = on;
        if (on) EnsureGlobalConfig();
        foreach (var ch in _channels) ResetCurveStateCore(ch);
        Kick();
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
                netTodayUpBytes = s.TodayNetUpBytes ?? 0,
                netTodayDownBytes = s.TodayNetDownBytes ?? 0,
                heartRate = s.HeartRate,
                heartRateDevice = s.HeartRateDevice,
                heartRateStatus = s.HeartRateStatus,
                diskReadBps = s.DiskReadBps,
                diskWriteBps = s.DiskWriteBps,
                diskMaxTemp = s.DiskMaxTemp,
                topCpuProcess = s.TopCpuProcess,
                topMemProcess = s.TopMemProcess,
                topDiskReadProcess = s.TopDiskReadProcess,
                topDiskWriteProcess = s.TopDiskWriteProcess,
                alarm = false,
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

    
    public void RestoreAllAuto()
    {
        if (_boostUntil.HasValue) { _boostUntil = null; _boostSnap = null; _boostPrevPreset = ""; }
        _cfg.GlobalControl = false;
        foreach (var ch in _channels)
        {
            var cc = GetCfg(ch);
            cc.Mode = FanMode.Curve;
            cc.Points = GetPresetPoints("low", ch.Id);
            cc.TempSource = TempSources.DefaultFor(ch.Kind);
            ResetCurveStateCore(ch);
        }
        _cfg.ActivePreset = "";
        _cfg.ActiveChannelPresets?.Clear();
        _cfg.ActiveGlobalPreset = "";
        Kick();
    }

    private void ExitBoostForManualPreset()
    {
        if (_boostUntil.HasValue)
        {
            // 手动点预设 = 退出加速，直接应用新预设（不恢复旧快照）
            _boostUntil = null;
            _boostSnap = null;
        }
    }

    /// <summary>把预设应用并选中到单个风扇通道（其他风扇不受影响）。</summary>
    public void ApplyPresetToChannel(string channelId, string key)
    {
        string norm = CurvePresets.NormalizeKey(key);
        if (string.IsNullOrEmpty(norm) || !_channelById.ContainsKey(channelId)) return;
        ExitBoostForManualPreset();
        ApplyChannelPresetCore(channelId, norm);
        Kick();
    }

    private void ApplyChannelPresetCore(string channelId, string norm)
    {
        if (_channelById.TryGetValue(channelId, out var ch))
        {
            var cc = GetCfg(ch);
            cc.Mode = FanMode.Curve;
            cc.Points = GetPresetPoints(norm, channelId);
            if (string.IsNullOrEmpty(cc.TempSource) || !TempSources.AllowedForKind(ch.Kind, cc.TempSource))
                cc.TempSource = TempSources.DefaultFor(ch.Kind);
            ResetCurveStateCore(ch);
        }
        _cfg.ActiveChannelPresets ??= new Dictionary<string, string>();
        _cfg.ActiveChannelPresets[channelId] = norm;
    }

    /// <summary>把全局预设应用并选中到所有可控风扇。</summary>
    public void ApplyGlobalPreset(string key)
    {
        string norm = CurvePresets.NormalizeKey(key);
        if (string.IsNullOrEmpty(norm)) return;
        ExitBoostForManualPreset();
        var g = EnsureGlobalConfig();
        g.Mode = FanMode.Curve;
        g.Points = GetPresetPoints(norm, GlobalScope);
        g.TempSource = TempSources.GlobalKey;
        _cfg.GlobalControl = true;
        _cfg.ActiveGlobalPreset = norm;
        foreach (var ch in _channels) ResetCurveStateCore(ch);
        Kick();
    }

    /// <summary>兼容外部 CLI/快捷调用：全局模式下应用全局预设，否则给每个风扇应用各自预设。</summary>
    public void ApplyPreset(string key)
    {
        if (_cfg.GlobalControl)
        {
            ApplyGlobalPreset(key);
            return;
        }
        ExitBoostForManualPreset();
        string norm = CurvePresets.NormalizeKey(key);
        if (string.IsNullOrEmpty(norm)) norm = "low";
        foreach (var ch in _channels) ApplyChannelPresetCore(ch.Id, norm);
        _cfg.ActivePreset = norm;
        Kick();
    }

    private void ApplyPresetCore(string key)
    {
        string norm = CurvePresets.NormalizeKey(key);
        bool isAuto = string.Equals(key, "auto", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(norm)) norm = "low";
        foreach (var ch in _channels)
        {
            if (!ch.HasControl) continue;
            var cc = GetCfg(ch);
            cc.Mode = FanMode.Curve;
            cc.Points = GetPresetPoints(norm);
            cc.TempSource = TempSources.DefaultFor(ch.Kind);
            ResetCurveStateCore(ch);
        }
        _cfg.ActivePreset = isAuto ? "" : norm;
    }

    public ChannelConfig GetConfig(string id)
    {
        if (string.Equals(id, GlobalScope, StringComparison.OrdinalIgnoreCase))
            return EnsureGlobalConfig();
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
        try { _bandHeartRate.Dispose(); } catch { }
        lock (_pollLock)
        {
            try { SaveTrendHistoryIfDue(DateTime.UtcNow, true); } catch { }
            try { SaveRankHistoryIfDue(DateTime.UtcNow, true); } catch { }
            try { DailyNetTracker.Flush(); } catch { }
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
            try { if (_gpuQuery != IntPtr.Zero) PdhCloseQuery(_gpuQuery); } catch { }
            _gpuQuery = IntPtr.Zero;
            try { if (_gpuLoadQuery != IntPtr.Zero) PdhCloseQuery(_gpuLoadQuery); } catch { }
            _gpuLoadQuery = IntPtr.Zero;
            try { _computer.Close(); } catch { }
                    }
    }
}