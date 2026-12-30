using System;
using System.IO;
using System.Runtime.InteropServices;

namespace HubSMX;

/// <summary>
/// 进程内共享的 ADLX 会话。ADLX 每个进程只能初始化一次，
/// 显卡风扇调校（AdlxGpuFan）和显卡功耗（AmdAdlxPower）必须共用同一个 IADLXSystem。
/// </summary>
internal static class AdlxRuntime
{
    private const string DllName = "amdadlx64.dll";
    private const ulong FallbackVersion = (1UL << 48) | (5UL << 32) | 124UL;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int QueryFullVersionFn(out ulong version);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Initialize2Fn(ulong version, out IntPtr system, out IntPtr adlMapping);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TerminateFn();

    private static readonly object Gate = new();
    private static IntPtr _module;
    private static IntPtr _system;
    private static TerminateFn _terminate;
    private static int _refs;

    /// <summary>获取共享的 IADLXSystem；成功后必须成对调用 Release。</summary>
    public static IntPtr Acquire(out string error)
    {
        error = "";
        lock (Gate)
        {
            if (_system != IntPtr.Zero)
            {
                _refs++;
                return _system;
            }

            try
            {
                string path = Path.Combine(Environment.SystemDirectory, DllName);
                if (File.Exists(path))
                {
                    if (!NativeLibrary.TryLoad(path, out _module))
                    {
                        error = "加载 AMD ADLX 组件失败";
                        return IntPtr.Zero;
                    }
                }
                else if (!NativeLibrary.TryLoad(DllName, out _module))
                {
                    error = "未找到 AMD ADLX 组件";
                    return IntPtr.Zero;
                }

                ulong version = 0;
                try
                {
                    if (NativeLibrary.TryGetExport(_module, "ADLXQueryFullVersion", out IntPtr qvPtr) && qvPtr != IntPtr.Zero)
                    {
                        var qv = Marshal.GetDelegateForFunctionPointer<QueryFullVersionFn>(qvPtr);
                        if (qv(out ulong v) != 0 || v == 0) version = 0; else version = v;
                    }
                }
                catch { }
                if (version == 0) version = FallbackVersion;

                if (!NativeLibrary.TryGetExport(_module, "ADLXInitialize2", out IntPtr initPtr) || initPtr == IntPtr.Zero)
                {
                    error = "AMD ADLX 版本过旧";
                    CleanupModule();
                    return IntPtr.Zero;
                }
                var init = Marshal.GetDelegateForFunctionPointer<Initialize2Fn>(initPtr);
                int rc = init(version, out IntPtr sys, out _);
                if (rc != 0 || sys == IntPtr.Zero)
                {
                    error = $"ADLX 初始化失败（{rc}）";
                    CleanupModule();
                    return IntPtr.Zero;
                }

                _system = sys;
                _refs = 1;
                try
                {
                    if (NativeLibrary.TryGetExport(_module, "ADLXTerminate", out IntPtr termPtr) && termPtr != IntPtr.Zero)
                        _terminate = Marshal.GetDelegateForFunctionPointer<TerminateFn>(termPtr);
                }
                catch { _terminate = null; }
                return _system;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                CleanupModule();
                return IntPtr.Zero;
            }
        }
    }

    public static void Release()
    {
        lock (Gate)
        {
            if (_refs <= 0) return;
            _refs--;
            if (_refs > 0) return;

            try { _terminate?.Invoke(); } catch { }
            _terminate = null;
            _system = IntPtr.Zero;
            CleanupModule();
        }
    }

    private static void CleanupModule()
    {
        if (_module != IntPtr.Zero)
        {
            try { NativeLibrary.Free(_module); } catch { }
            _module = IntPtr.Zero;
        }
    }
}