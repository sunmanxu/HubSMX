using System;
using System.Runtime.InteropServices;

namespace HubSMX;

/// <summary>面板隐藏后裁剪工作集，降低常驻后台时的任务管理器内存占用；不做全堆压缩，避免临时扩大私有提交。</summary>
internal static class MemoryTrim
{
    [DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    private static DateTime _last = DateTime.MinValue;

    public static void TrimNow(bool force = false)
    {
        try
        {
            if (!force && (DateTime.Now - _last).TotalSeconds < 20) return;
            _last = DateTime.Now;
            EmptyWorkingSet(System.Diagnostics.Process.GetCurrentProcess().Handle);
        }
        catch { }
    }
}