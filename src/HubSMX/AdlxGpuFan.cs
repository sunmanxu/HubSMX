using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace HubSMX;

/// <summary>
/// AMD 显卡风扇控制（ADLX Manual Fan Tuning）。
/// LHM 0.9.6 走旧的 ADL Overdrive5 接口，RDNA3（如 RX 7900 XT）会忽略写入；
/// 这里直接调用 AMD 显示驱动自带的 amdadlx64.dll（不依赖 Adrenalin 面板，驱动装了就有）。
/// </summary>
public sealed class AdlxGpuFan : IDisposable
{
    private const ulong AdlxFullVersion = (2UL << 48) | (0UL << 32) | (0UL << 16) | 125UL;
    private const string FanTuningIid = "IADLXManualFanTuning";

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string path);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr module);

    [DllImport("kernel32", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlxInit2Fn(ulong version, out IntPtr system, out IntPtr adlMapping);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlxInitFn(ulong version, out IntPtr system);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlxTerminateFn();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetIntPtrFn(IntPtr self, out IntPtr value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetUIntFn(IntPtr self, out uint value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint UIntFn(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetBoolFn(IntPtr self, out byte value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetIntFn(IntPtr self, out int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetIntFn(IntPtr self, int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetBoolFn(IntPtr self, byte value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetStringFn(IntPtr self, out IntPtr value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetGpuFn(IntPtr self, uint index, out IntPtr gpu);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetGpuAndBoolFn(IntPtr self, IntPtr gpu, out byte value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetGpuAndInterfaceFn(IntPtr self, IntPtr gpu, out IntPtr iface);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ResetGpuFn(IntPtr self, IntPtr gpu);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfaceFn(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string iid, out IntPtr iface);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetStatesFn(IntPtr self, out IntPtr list);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ListAtFn(IntPtr self, uint index, out IntPtr item);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetStatesFn(IntPtr self, IntPtr list);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetRangesFn(IntPtr self, out AdlxIntRange speed, out AdlxIntRange temperature);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetIntWithIndexFn(IntPtr self, IntPtr gpu, out int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReleaseFn(IntPtr self);

    private delegate int ReleaseFnNoArg();

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlxIntRange
    {
        public int Min;
        public int Max;
        public int Step;
    }

    private readonly object _gate = new();
    private IntPtr _module;
    private IntPtr _system;
    private IntPtr _gpuList;
    private IntPtr _gpu;
    private IntPtr _tuningServices;
    private IntPtr _fanIfc;
    private IntPtr _fan;
    private IntPtr _states;
    private IntPtr[] _stateItems = Array.Empty<IntPtr>();
    private AdlxTerminateFn _terminate;

    private int[] _origTemps = Array.Empty<int>();
    private int[] _origSpeeds = Array.Empty<int>();
    private bool _zeroSupported;
    private byte _origZero;
    private bool _controlling;
    private bool _disposed;
    private int _lastApplied = int.MinValue;
    private DateTime _lastResetUtc = DateTime.MinValue;

    public string LastError { get; private set; } = "";
    public int MinPercent { get; private set; } = 0;
    public int MaxPercent { get; private set; } = 100;
    public string GpuName { get; private set; } = "";

    private static T Slot<T>(IntPtr obj, int index) where T : Delegate
    {
        IntPtr vtbl = Marshal.ReadIntPtr(obj);
        IntPtr fn = Marshal.ReadIntPtr(vtbl, index * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fn);
    }

    private static void Release(IntPtr obj)
    {
        if (obj == IntPtr.Zero) return;
        try { Slot<ReleaseFn>(obj, 1)(obj); } catch { }
    }

    private static string ReadAnsi(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return "";
        try { return Marshal.PtrToStringAnsi(ptr) ?? ""; } catch { return ""; }
    }

    /// <summary>尝试初始化 ADLX 并拿到支持手动风扇调校的 AMD 显卡；没有 AMD 驱动/ADLX 时返回 null。</summary>
    public static AdlxGpuFan TryCreate(string gpuNameHint)
    {
        var fan = new AdlxGpuFan();
        if (fan.Init(gpuNameHint)) return fan;
        fan.Dispose();
        return null;
    }

    private bool Init(string gpuNameHint)
    {
        _module = LoadLibrary("amdadlx64.dll");
        if (_module == IntPtr.Zero)
        {
            LastError = "未找到 amdadlx64.dll（需要安装 AMD 显卡驱动）";
            return false;
        }

        IntPtr init2 = GetProcAddress(_module, "ADLXInitialize2");
        IntPtr init1 = GetProcAddress(_module, "ADLXInitialize");
        IntPtr term = GetProcAddress(_module, "ADLXTerminate");
        if (term == IntPtr.Zero || (init2 == IntPtr.Zero && init1 == IntPtr.Zero))
        {
            LastError = "amdadlx64.dll 缺少 ADLX 初始化接口";
            return false;
        }
        _terminate = Marshal.GetDelegateForFunctionPointer<AdlxTerminateFn>(term);

        int res;
        try
        {
            if (init2 != IntPtr.Zero)
            {
                res = Marshal.GetDelegateForFunctionPointer<AdlxInit2Fn>(init2)(AdlxFullVersion, out _system, out _);
            }
            else
            {
                res = Marshal.GetDelegateForFunctionPointer<AdlxInitFn>(init1)(AdlxFullVersion, out _system);
            }
        }
        catch (Exception ex)
        {
            LastError = "ADLX 初始化异常：" + ex.Message;
            return false;
        }

        if (res != 0 || _system == IntPtr.Zero)
        {
            LastError = $"ADLX 初始化失败（返回码 {res}）";
            return false;
        }

        // IADLXSystem::GetGPUs / GetGPUTuningServices
        if (Slot<GetIntPtrFn>(_system, 1)(_system, out _gpuList) != 0 || _gpuList == IntPtr.Zero)
        {
            LastError = "ADLX 获取显卡列表失败";
            return false;
        }
        if (Slot<GetIntPtrFn>(_system, 8)(_system, out _tuningServices) != 0 || _tuningServices == IntPtr.Zero)
        {
            LastError = "ADLX 获取调校服务失败";
            return false;
        }

        uint gpuCount = Slot<UIntFn>(_gpuList, 3)(_gpuList);
        IntPtr chosenGpu = IntPtr.Zero;
        string chosenName = "";
        for (uint i = 0; i < gpuCount; i++)
        {
            if (Slot<GetGpuFn>(_gpuList, 11)(_gpuList, i, out IntPtr gpu) != 0 || gpu == IntPtr.Zero) continue;
            Slot<GetStringFn>(gpu, 7)(gpu, out IntPtr namePtr);
            string name = ReadAnsi(namePtr);
            byte supported = 0;
            int supRes = Slot<GetGpuAndBoolFn>(_tuningServices, 10)(_tuningServices, gpu, out supported);
            if (supRes == 0 && supported != 0)
            {
                // 多 AMD 显卡时优先名字和 LHM 对得上的那块
                bool nameMatch = string.IsNullOrWhiteSpace(gpuNameHint) ||
                                 name.IndexOf(gpuNameHint, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 gpuNameHint.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0;
                bool better = chosenGpu == IntPtr.Zero || nameMatch;
                if (better)
                {
                    if (chosenGpu != IntPtr.Zero) Release(chosenGpu);
                    chosenGpu = gpu;
                    chosenName = name;
                    if (nameMatch) break;
                    continue;
                }
            }
            Release(gpu);
        }

        if (chosenGpu == IntPtr.Zero)
        {
            LastError = "显卡不支持 ADLX 手动风扇调校";
            return false;
        }
        _gpu = chosenGpu;
        GpuName = chosenName;

        int getFanRes = Slot<GetGpuAndInterfaceFn>(_tuningServices, 16)(_tuningServices, _gpu, out _fanIfc);
        if (getFanRes != 0 || _fanIfc == IntPtr.Zero)
        {
            LastError = $"获取风扇调校接口失败（{getFanRes}）";
            return false;
        }

        int qiRes = Slot<QueryInterfaceFn>(_fanIfc, 2)(_fanIfc, FanTuningIid, out _fan);
        if (qiRes != 0 || _fan == IntPtr.Zero)
        {
            LastError = $"查询 IADLXManualFanTuning 失败（{qiRes}）";
            return false;
        }

        if (Slot<GetRangesFn>(_fan, 3)(_fan, out AdlxIntRange speedRange, out _) == 0)
        {
            MinPercent = Math.Clamp(speedRange.Min, 0, 100);
            MaxPercent = Math.Clamp(speedRange.Max, MinPercent, 100);
        }

        if (Slot<GetStatesFn>(_fan, 4)(_fan, out _states) != 0 || _states == IntPtr.Zero)
        {
            LastError = "读取显卡风扇曲线失败";
            return false;
        }

        uint stateCount = Slot<UIntFn>(_states, 3)(_states);
        if (stateCount == 0)
        {
            LastError = "显卡风扇曲线为空";
            return false;
        }
        _stateItems = new IntPtr[stateCount];
        for (uint i = 0; i < stateCount; i++)
        {
            if (Slot<ListAtFn>(_states, 11)(_states, i, out IntPtr st) != 0 || st == IntPtr.Zero)
            {
                LastError = "读取显卡风扇曲线节点失败";
                return false;
            }
            _stateItems[i] = st;
        }

        if (Slot<GetBoolFn>(_fan, 8)(_fan, out byte zsup) == 0) _zeroSupported = zsup != 0;
        if (_zeroSupported)
        {
            Slot<GetBoolFn>(_fan, 9)(_fan, out _origZero);
        }

        SnapshotOriginalStates();
        LastError = "";
        return true;
    }

    private void SnapshotOriginalStates()
    {
        int n = _stateItems.Length;
        _origTemps = new int[n];
        _origSpeeds = new int[n];
        for (int i = 0; i < n; i++)
        {
            Slot<GetIntFn>(_stateItems[i], 5)(_stateItems[i], out int temp);
            Slot<GetIntFn>(_stateItems[i], 3)(_stateItems[i], out int speed);
            _origTemps[i] = temp;
            _origSpeeds[i] = speed;
        }
    }

    private bool ReadBackMatches(int target)
    {
        if (Slot<GetStatesFn>(_fan, 4)(_fan, out IntPtr current) != 0 || current == IntPtr.Zero) return false;
        try
        {
            if (Slot<UIntFn>(current, 3)(current) == 0) return false;
            if (Slot<ListAtFn>(current, 11)(current, 0, out IntPtr state) != 0 || state == IntPtr.Zero) return false;
            try
            {
                if (Slot<GetIntFn>(state, 3)(state, out int speed) != 0) return false;
                return Math.Abs(speed - target) <= 1;
            }
            finally { Release(state); }
        }
        finally { Release(current); }
    }

    private bool ApplyTarget(int target)
    {
        for (int i = 0; i < _stateItems.Length; i++)
        {
            if (Slot<SetIntFn>(_stateItems[i], 4)(_stateItems[i], target) != 0)
            {
                LastError = "写入显卡风扇曲线节点失败";
                return false;
            }
        }

        int res = Slot<SetStatesFn>(_fan, 7)(_fan, _states);
        if (res != 0)
        {
            LastError = $"设置显卡风扇转速失败（{res}）";
            return false;
        }
        if (ReadBackMatches(target)) return true;

        // 有些机器在 Adrenalin 里改过调校（IsAtFactory=false）时，ADLX 会返回成功但实际不生效。
        // 与 FanControl 的处理一致：重置显卡调校再写入；只重置显卡调校参数，不改硬件/BIOS。
        if ((DateTime.UtcNow - _lastResetUtc).TotalSeconds < 5) return false;
        _lastResetUtc = DateTime.UtcNow;
        int resetRes = Slot<ResetGpuFn>(_tuningServices, 5)(_tuningServices, _gpu);
        if (resetRes != 0)
        {
            LastError = $"重置显卡调校失败（{resetRes}）";
            return false;
        }

        // 重置后原曲线变成出厂曲线，后续恢复控制权也按出厂曲线还回去
        if (_zeroSupported) Slot<GetBoolFn>(_fan, 9)(_fan, out _origZero);
        SnapshotOriginalStates();
        if (Slot<GetStatesFn>(_fan, 4)(_fan, out IntPtr afterReset) == 0 && afterReset != IntPtr.Zero)
        {
            try
            {
                uint count = Math.Min(Slot<UIntFn>(afterReset, 3)(afterReset), (uint)_origSpeeds.Length);
                for (uint i = 0; i < count; i++)
                {
                    if (Slot<ListAtFn>(afterReset, 11)(afterReset, i, out IntPtr st) != 0 || st == IntPtr.Zero) continue;
                    try
                    {
                        Slot<GetIntFn>(st, 5)(st, out int t);
                        Slot<GetIntFn>(st, 3)(st, out int s);
                        _origTemps[i] = t;
                        _origSpeeds[i] = s;
                    }
                    finally { Release(st); }
                }
            }
            finally { Release(afterReset); }
        }

        for (int i = 0; i < _stateItems.Length; i++)
        {
            Slot<SetIntFn>(_stateItems[i], 4)(_stateItems[i], target);
        }
        res = Slot<SetStatesFn>(_fan, 7)(_fan, _states);
        if (res != 0)
        {
            LastError = $"重置后设置显卡风扇失败（{res}）";
            return false;
        }
        if (!ReadBackMatches(target))
        {
            LastError = "显卡驱动未接受风扇转速设置";
            return false;
        }
        LastError = "";
        return true;
    }

    /// <summary>手动接管风扇并设置固定百分比；0 或以下会交还驱动默认曲线。</summary>
    public bool SetPercent(double percent)
    {
        lock (_gate)
        {
            if (_disposed || _fan == IntPtr.Zero) return false;
            if (percent <= 0.5) return ReleaseControl();
            int target = (int)Math.Round(percent);
            target = Math.Clamp(target, Math.Max(1, MinPercent), Math.Max(1, MaxPercent));
            if (_controlling && _lastApplied == target) return true;

            if (!_controlling)
            {
                if (_zeroSupported) Slot<SetBoolFn>(_fan, 10)(_fan, 0);
                _controlling = true;
            }

            if (!ApplyTarget(target)) return false;
            _lastApplied = target;
            return true;
        }
    }

    /// <summary>恢复接管前的显卡风扇曲线与 ZeroRPM 状态。</summary>
    public bool ReleaseControl()
    {
        lock (_gate)
        {
            if (_disposed || _fan == IntPtr.Zero) return false;
            if (!_controlling)
            {
                _lastApplied = int.MinValue;
                return true;
            }

            for (int i = 0; i < _stateItems.Length && i < _origSpeeds.Length; i++)
            {
                Slot<SetIntFn>(_stateItems[i], 6)(_stateItems[i], _origTemps[i]);
                Slot<SetIntFn>(_stateItems[i], 4)(_stateItems[i], _origSpeeds[i]);
            }
            int res = Slot<SetStatesFn>(_fan, 7)(_fan, _states);
            if (_zeroSupported) Slot<SetBoolFn>(_fan, 10)(_fan, _origZero);
            _controlling = false;
            _lastApplied = int.MinValue;
            if (res != 0)
            {
                LastError = $"恢复显卡风扇曲线失败（{res}）";
                return false;
            }
            LastError = "";
            return true;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            try { if (_fan != IntPtr.Zero) ReleaseControl(); } catch { }
            _disposed = true;

            for (int i = 0; i < _stateItems.Length; i++) Release(_stateItems[i]);
            _stateItems = Array.Empty<IntPtr>();
            Release(_states); _states = IntPtr.Zero;
            Release(_fan); _fan = IntPtr.Zero;
            Release(_fanIfc); _fanIfc = IntPtr.Zero;
            Release(_tuningServices); _tuningServices = IntPtr.Zero;
            Release(_gpu); _gpu = IntPtr.Zero;
            Release(_gpuList); _gpuList = IntPtr.Zero;
            // IADLXSystem 是单例，不需要 Release，只调用 ADLXTerminate
            _system = IntPtr.Zero;
            try { _terminate?.Invoke(); } catch { }
            _terminate = null;
            if (_module != IntPtr.Zero)
            {
                try { FreeLibrary(_module); } catch { }
                _module = IntPtr.Zero;
            }
        }
    }
}