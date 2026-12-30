using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace HubSMX;

public sealed class GpuPowerInfo
{
    public bool Ok;
    public string Vendor = "";
    /// <summary>AMD ADLX 使用相对默认值的百分比偏移（-10 ~ +15），NVIDIA 使用瓦。</summary>
    public bool IsPercent;
    public double Min;
    public double Default;
    public double Max;
    public double Current;
    public string Error = "";
}

public sealed class GpuPowerSetResult
{
    public bool Ok;
    public string Error = "";
}

/// <summary>
/// 读取/设置显卡功率上限：
/// NVIDIA 通过 nvidia-smi（瓦）；AMD 通过 ADLX ManualPowerTuning（百分比，与驱动面板一致）。
/// </summary>
public static class GpuPowerService
{
    private static string ResolveNvidiaSmi()
    {
        string sys = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
        if (File.Exists(sys)) return sys;
        string nvsmi = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe");
        if (File.Exists(nvsmi)) return nvsmi;
        return null;
    }

    public static GpuPowerInfo Query()
    {
        GpuPowerInfo nv = null;
        string smi = ResolveNvidiaSmi();
        if (smi != null)
        {
            nv = QueryNvidia(smi);
            if (nv.Ok) return nv;
        }

        GpuPowerInfo amd = AmdAdlxPower.Query();
        if (amd.Ok) return amd;

        if (nv != null) return nv;
        return amd;
    }

    public static GpuPowerSetResult SetLimit(int value)
    {
        string smi = ResolveNvidiaSmi();
        if (smi != null)
        {
            GpuPowerSetResult nv = SetNvidia(smi, value);
            if (nv.Ok) return nv;
            GpuPowerSetResult amd = AmdAdlxPower.SetLimit(value);
            if (amd.Ok) return amd;
            return nv;
        }
        return AmdAdlxPower.SetLimit(value);
    }

    private static GpuPowerInfo QueryNvidia(string smi)
    {
        var info = new GpuPowerInfo { Vendor = "NVIDIA" };
        try
        {
            int code = Run(smi, "--query-gpu=power.min_limit,power.default_limit,power.max_limit,power.limit --format=csv,noheader,nounits", out string output);
            if (code != 0)
            {
                info.Error = $"nvidia-smi 退出码 {code}";
                return info;
            }
            string line = "";
            foreach (string l in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!string.IsNullOrWhiteSpace(l)) { line = l.Trim(); break; }
            }
            if (line.Length == 0)
            {
                info.Error = "未读取到显卡功耗信息";
                return info;
            }
            string[] parts = line.Split(',');
            if (parts.Length < 4 ||
                !double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double min) ||
                !double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double def) ||
                !double.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double max) ||
                !double.TryParse(parts[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double cur))
            {
                info.Error = "显卡功耗信息格式无法解析";
                return info;
            }
            if (min <= 0 || max <= min)
            {
                info.Error = "显卡不支持调节功耗上限";
                return info;
            }
            info.IsPercent = false;
            info.Min = min;
            info.Default = def;
            info.Max = max;
            info.Current = cur;
            info.Ok = true;
        }
        catch (Exception ex)
        {
            info.Error = ex.Message;
        }
        return info;
    }

    private static GpuPowerSetResult SetNvidia(string smi, int watts)
    {
        var res = new GpuPowerSetResult();
        try
        {
            int code = Run(smi, $"-pl {watts}", out _);
            if (code == 0)
            {
                res.Ok = true;
                return res;
            }
            res.Error = $"nvidia-smi 退出码 {code}";
        }
        catch (Exception ex)
        {
            res.Error = ex.Message;
        }
        return res;
    }

    private static int Run(string exe, string args, out string output)
    {
        output = "";
        var psi = new ProcessStartInfo(exe, args)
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
        if (!p.WaitForExit(10000))
        {
            try { p.Kill(); } catch { }
            return -2;
        }
        output = (stdout + "\n" + stderr).Trim();
        return p.ExitCode;
    }
}

/// <summary>
/// AMD 显卡功率上限：通过系统自带 amdadlx64.dll 的 ADLX C 接口（vtable）读写。
/// 与 AMD Software 里的最大功率限制一致，返回的是相对默认值的百分比偏移。
/// </summary>
internal static class AmdAdlxPower
{
    private static readonly object Gate = new();
    private static readonly BlockingCollection<Action> StaQueue = new();
    private static Thread _staThread;
    private static bool _ready;
    private static DateTime _lastInitAttemptUtc = DateTime.MinValue;
    private static IntPtr _system;
    private static IntPtr _tuningService;
    private static IntPtr _powerTuning;
    private static int _min, _max, _step = 1, _default;
    private static string _initError = "未检测到 AMD 显卡";

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetGPUsFn(IntPtr self, out IntPtr gpus);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetGPUTuningServicesFn(IntPtr self, out IntPtr services);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint SizeFn(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AtGPUListFn(IntPtr self, uint index, out IntPtr gpu);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int IsSupportedPowerFn(IntPtr self, IntPtr gpu, [MarshalAs(UnmanagedType.U1)] out bool supported);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetManualPowerTuningFn(IntPtr self, IntPtr gpu, out IntPtr iface);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPowerLimitRangeFn(IntPtr self, out AdlxIntRange range);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetIntFn(IntPtr self, out int value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetIntFn(IntPtr self, int value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfaceFn(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string iid, out IntPtr iface);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReleaseFn(IntPtr self);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    /// <summary>ADLX 调用统一放到专用 STA 线程执行。</summary>
    private static T InvokeSta<T>(Func<T> func)
    {
        lock (Gate)
        {
            if (_staThread == null)
            {
                _staThread = new Thread(() =>
                {
                    try { CoInitializeEx(IntPtr.Zero, 2); } catch { }
                    foreach (Action action in StaQueue.GetConsumingEnumerable())
                    {
                        try { action(); } catch { }
                    }
                })
                {
                    IsBackground = true,
                    Name = "HubSMX-ADLX",
                };
                _staThread.SetApartmentState(ApartmentState.STA);
                _staThread.Start();
            }
        }
        if (Thread.CurrentThread == _staThread) return func();
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        StaQueue.Add(() =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task.GetAwaiter().GetResult();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlxIntRange
    {
        public int Min;
        public int Max;
        public int Step;
    }

    private static T Del<T>(IntPtr obj, int vtableIndex) where T : Delegate
    {
        IntPtr vtbl = Marshal.ReadIntPtr(obj);
        IntPtr fn = Marshal.ReadIntPtr(vtbl, vtableIndex * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fn);
    }

    private static void Release(IntPtr obj)
    {
        if (obj == IntPtr.Zero) return;
        try { Del<ReleaseFn>(obj, 1)(obj); } catch { }
    }

    private static bool EnsureInit()
    {
        if (_ready) return true;
        // 启动时 LHM 也会初始化显卡库，ADLX 首次初始化可能短暂失败，允许后续重试
        if ((DateTime.UtcNow - _lastInitAttemptUtc).TotalMilliseconds < 600) return false;
        _lastInitAttemptUtc = DateTime.UtcNow;
        try
        {
            // 与 AdlxGpuFan 共用同一个 ADLX 会话，重复初始化会返回失败
            _system = AdlxRuntime.Acquire(out string adlxError);
            if (_system == IntPtr.Zero)
            {
                _initError = adlxError;
                return false;
            }

            IntPtr gpus = IntPtr.Zero;
            IntPtr services = IntPtr.Zero;
            int grc = Del<GetGPUsFn>(_system, 1)(_system, out gpus);
            int src = Del<GetGPUTuningServicesFn>(_system, 8)(_system, out services);
            if (grc != 0 || src != 0 || gpus == IntPtr.Zero || services == IntPtr.Zero)
            {
                Release(gpus);
                Release(services);
                _initError = "AMD 显卡调优服务不可用";
                return false;
            }

            uint count = Del<SizeFn>(gpus, 3)(gpus);
            var at = Del<AtGPUListFn>(gpus, 11);
            for (uint i = 0; i < count; i++)
            {
                IntPtr gpu = IntPtr.Zero;
                if (at(gpus, i, out gpu) != 0 || gpu == IntPtr.Zero) continue;

                bool supported = false;
                int supRc = Del<IsSupportedPowerFn>(services, 11)(services, gpu, out supported);
                if (supRc != 0 || !supported)
                {
                    Release(gpu);
                    continue;
                }

                IntPtr iface = IntPtr.Zero;
                int getRc = Del<GetManualPowerTuningFn>(services, 17)(services, gpu, out iface);
                Release(gpu);
                if (getRc != 0 || iface == IntPtr.Zero) continue;

                AdlxIntRange range = default;
                int rangeRc = Del<GetPowerLimitRangeFn>(iface, 3)(iface, out range);
                if (rangeRc != 0 || range.Max <= range.Min)
                {
                    Release(iface);
                    continue;
                }

                int step = range.Step > 0 ? range.Step : 1;
                int def = 0;
                try
                {
                    IntPtr iface1 = IntPtr.Zero;
                    if (Del<QueryInterfaceFn>(iface, 2)(iface, "IADLXManualPowerTuning1", out iface1) == 0 && iface1 != IntPtr.Zero)
                    {
                        if (Del<GetIntFn>(iface1, 10)(iface1, out int d) == 0) def = d;
                        Release(iface1);
                    }
                }
                catch { }

                _powerTuning = iface;
                _tuningService = services;
                _min = range.Min;
                _max = range.Max;
                _step = step;
                _default = Math.Clamp(def, _min, _max);
                Release(gpus);
                _ready = true;
                return true;
            }

            Release(gpus);
            Release(services);
            _initError = "当前 AMD 显卡不支持调节功率上限";
        }
        catch (Exception ex)
        {
            _initError = ex.Message;
        }
        return false;
    }

    public static GpuPowerInfo Query()
    {
        return InvokeSta(QueryCore);
    }

    private static GpuPowerInfo QueryCore()
    {
        var info = new GpuPowerInfo { Vendor = "AMD", IsPercent = true };
        lock (Gate)
        {
            if (!EnsureInit())
            {
                info.Error = _initError;
                return info;
            }
            try
            {
                int rc = Del<GetIntFn>(_powerTuning, 4)(_powerTuning, out int cur);
                if (rc != 0)
                {
                    info.Error = $"ADLX 读取失败（{rc}）";
                    return info;
                }
                info.Min = _min;
                info.Max = _max;
                info.Default = _default;
                info.Current = cur;
                info.Ok = true;
            }
            catch (Exception ex)
            {
                info.Error = ex.Message;
            }
        }
        return info;
    }

    public static GpuPowerSetResult SetLimit(int percent)
    {
        return InvokeSta(() => SetLimitCore(percent));
    }

    private static GpuPowerSetResult SetLimitCore(int percent)
    {
        var res = new GpuPowerSetResult();
        lock (Gate)
        {
            if (!EnsureInit())
            {
                res.Error = _initError;
                return res;
            }
            try
            {
                int target = Math.Clamp(percent, _min, _max);
                if (_step > 1)
                {
                    target = _min + (int)Math.Round((target - _min) / (double)_step) * _step;
                    target = Math.Clamp(target, _min, _max);
                }
                int rc = Del<SetIntFn>(_powerTuning, 5)(_powerTuning, target);
                if (rc == 0) res.Ok = true;
                else res.Error = $"ADLX 设置失败（{rc}）";
            }
            catch (Exception ex)
            {
                res.Error = ex.Message;
            }
        }
        return res;
    }
}