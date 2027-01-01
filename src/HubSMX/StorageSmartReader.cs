using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace HubSMX;

/// <summary>
/// 直接读取 NVMe SMART/Health 日志中的 0E（Media and Data Integrity Errors）计数；
/// 对 SATA 盘尝试 ATA SMART READ DATA 的 0E 属性。读取失败时返回未知，绝不误报。
/// </summary>
public static class StorageSmartReader
{
    private sealed class CacheEntry
    {
        public DateTime At;
        public bool Known;
        public ulong ZeroE;
    }

    private static readonly Dictionary<int, CacheEntry> Cache = new();
    private static readonly object CacheLock = new();

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr h, uint code, byte[] inBuf, uint inSize, byte[] outBuf, uint outSize, out uint ret, IntPtr ov);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr h, uint code, IntPtr inBuf, uint inSize, IntPtr outBuf, uint outSize, out uint ret, IntPtr ov);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    public static bool TryReadZeroE(int diskIndex, out ulong count)
    {
        count = 0;
        if (diskIndex < 0) return false;
        lock (CacheLock)
        {
            if (Cache.TryGetValue(diskIndex, out var c) && (DateTime.UtcNow - c.At).TotalSeconds < 8)
            {
                count = c.ZeroE;
                return c.Known;
            }
        }
        bool known = TryReadNvme(diskIndex, out count);
        if (!known) known = TryReadAta(diskIndex, out count);
        lock (CacheLock)
        {
            Cache[diskIndex] = new CacheEntry { At = DateTime.UtcNow, Known = known, ZeroE = count };
            // 防止热插拔后长期保留旧缓存
            if (Cache.Count > 32)
            {
                var keep = new List<int>();
                foreach (var kv in Cache)
                    if ((DateTime.UtcNow - kv.Value.At).TotalSeconds < 120) keep.Add(kv.Key);
                if (keep.Count == 0) Cache.Clear();
            }
        }
        return known;
    }

    private static IntPtr OpenDrive(int diskIndex)
    {
        return CreateFileW(@"\\.\PhysicalDrive" + diskIndex, GENERIC_READ | GENERIC_WRITE, 0,
            IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
    }

    /// <summary>NVMe SMART / Health Information Log (Log Identifier 02h) 中的 0E：Media and Data Integrity Errors（128-bit，字节 160–175）。</summary>
    private static bool TryReadNvme(int diskIndex, out ulong zeroE)
    {
        zeroE = 0;
        IntPtr h = OpenDrive(diskIndex);
        if (h == INVALID_HANDLE_VALUE) return false;
        try
        {
            const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
            const uint STORAGE_DEVICE_PROTOCOL_SPECIFIC_PROPERTY = 50;
            const int protocolSize = 40;
            const int logSize = 512;
            int len = 8 + protocolSize + logSize;
            byte[] buf = new byte[len];
            void W32(int off, uint v) => BitConverter.GetBytes(v).CopyTo(buf, off);
            W32(0, STORAGE_DEVICE_PROTOCOL_SPECIFIC_PROPERTY);
            W32(4, 0);           // PropertyStandardQuery
            W32(8, 3);           // ProtocolTypeNvme
            W32(12, 2);          // NVMeDataTypeLogPage
            W32(16, 2);          // NVME_LOG_PAGE_HEALTH_INFO
            W32(20, 0);          // sub value
            W32(24, protocolSize);
            W32(28, logSize);
            W32(32, 0);          // FixedProtocolReturnData
            W32(36, 0);
            W32(40, 0);
            W32(44, 0);
            bool ok = DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, buf, (uint)len, buf, (uint)len, out _, IntPtr.Zero);
            if (!ok) return false;
            uint dataOff = BitConverter.ToUInt32(buf, 8 + 16);
            uint dataLen = BitConverter.ToUInt32(buf, 8 + 20);
            int off = 8 + (int)dataOff;
            if (dataOff < protocolSize || dataLen < logSize || off + logSize > buf.Length) return false;
            ulong lo = BitConverter.ToUInt64(buf, off + 160);
            ulong hi = BitConverter.ToUInt64(buf, off + 168);
            zeroE = hi != 0 ? ulong.MaxValue : lo;
            return true;
        }
        catch { return false; }
        finally { try { CloseHandle(h); } catch { } }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ATA_PASS_THROUGH_DIRECT
    {
        public ushort Length;
        public ushort AtaFlags;
        public byte PathId;
        public byte TargetId;
        public byte Lun;
        public byte ReservedAsUchar;
        public uint DataTransferLength;
        public uint TimeOutValue;
        public uint ReservedAsUlong;
        public IntPtr DataBuffer;
        public byte Features;
        public byte LBACount;
        public byte LBANumber;
        public byte ICC;
        public byte Auxiliary;
        public byte Device;
        public byte Command;
        public byte Reserved;
    }

    /// <summary>SATA SMART READ DATA (0xB0 / 0xD0)：查找 ID=0x0E 的原始值。</summary>
    private static bool TryReadAta(int diskIndex, out ulong zeroE)
    {
        zeroE = 0;
        const uint IOCTL_ATA_PASS_THROUGH_DIRECT = 0x4D030;
        IntPtr h = OpenDrive(diskIndex);
        if (h == INVALID_HANDLE_VALUE) return false;
        IntPtr data = Marshal.AllocHGlobal(512);
        try
        {
            for (int i = 0; i < 512; i++) Marshal.WriteByte(data, i, 0);
            var apt = new ATA_PASS_THROUGH_DIRECT
            {
                Length = (ushort)Marshal.SizeOf<ATA_PASS_THROUGH_DIRECT>(),
                AtaFlags = 0x03,       // DATA_IN | DRDY_REQUIRED
                DataTransferLength = 512,
                TimeOutValue = 5,
                DataBuffer = data,
                Features = 0xD0,
                LBACount = 1,
                LBANumber = 0x4F,
                ICC = 0xC2,
                Device = 0xA0,
                Command = 0xB0
            };
            int inSize = Marshal.SizeOf<ATA_PASS_THROUGH_DIRECT>();
            IntPtr inPtr = Marshal.AllocHGlobal(inSize);
            try
            {
                Marshal.StructureToPtr(apt, inPtr, false);
                bool ok = DeviceIoControl(h, IOCTL_ATA_PASS_THROUGH_DIRECT, inPtr, (uint)inSize, inPtr, (uint)inSize, out _, IntPtr.Zero);
                if (!ok) return false;
                byte[] sm = new byte[512];
                Marshal.Copy(data, sm, 0, 512);
                for (int i = 0; i < 30; i++)
                {
                    int p = 2 + i * 12;
                    if (sm[p] != 0x0E) continue;
                    ulong raw = 0;
                    for (int b = 5; b >= 0; b--) raw = (raw << 8) | sm[p + 5 + b];
                    zeroE = raw;
                    return true;
                }
                return true; // 未找到 0E 属性按 0 处理（部分老盘没有该属性）
            }
            finally { Marshal.FreeHGlobal(inPtr); }
        }
        catch { return false; }
        finally
        {
            try { Marshal.FreeHGlobal(data); } catch { }
            try { CloseHandle(h); } catch { }
        }
    }
}
