using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace HubSMX;

/// <summary>
/// 将走势图点击所用的 Top5 进程排行历史压缩落盘，配合走势图曲线在重启/热更新后继续点击查看对应时刻的排行。
/// 文件：%LOCALAPPDATA%\HubSMX\rank-history.bin.gz（带 UTC 时间戳与版本号，损坏回退 .bak）。
/// </summary>
public static class RankHistoryStore
{
    private const uint Magic = 0x4B4E4352; // RCNK
    private const int Version = 1;

    public static string FilePath
    {
        get
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HubSMX");
            return Path.Combine(dir, "rank-history.bin.gz");
        }
    }

    public static List<ProcRankSample> Load(DateTime nowUtc, int keepMinutes)
    {
        var res = new List<ProcRankSample>();
        string path = FilePath;
        if (!TryLoad(path, nowUtc, keepMinutes, res))
            TryLoad(path + ".bak", nowUtc, keepMinutes, res);
        return res;
    }

    private static bool TryLoad(string path, DateTime nowUtc, int keepMinutes, List<ProcRankSample> res)
    {
        try
        {
            if (!File.Exists(path)) return false;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var br = new BinaryReader(gz, Encoding.UTF8, true);
            if (br.ReadUInt32() != Magic) return false;
            if (br.ReadInt32() != Version) return false;
            long savedTicks = br.ReadInt64();
            if (savedTicks <= 0) return false;
            _ = new DateTime(savedTicks, DateTimeKind.Utc);
            int count = br.ReadInt32();
            if (count < 0 || count > 5000) return false;
            var cut = nowUtc.AddMinutes(-keepMinutes);
            var future = nowUtc.AddMinutes(5);
            for (int i = 0; i < count; i++)
            {
                long ticks = br.ReadInt64();
                double dt = br.ReadDouble();
                DateTime time;
                try { time = new DateTime(ticks, DateTimeKind.Utc); }
                catch { return false; }
                var smp = new ProcRankSample
                {
                    Time = time,
                    Dt = dt,
                    Cpu = ReadList(br),
                    Gpu = ReadList(br),
                    Mem = ReadList(br),
                    Disk = ReadList(br),
                    Power = ReadList(br),
                    Load = ReadList(br),
                    Net = ReadList(br)
                };
                if (time >= cut && time <= future) res.Add(smp);
            }
            // 文件内按时间升序保存，读取后再次排序防御
            if (res.Count > 1) res.Sort((a, b) => a.Time.CompareTo(b.Time));
            return res.Count > 0;
        }
        catch { return false; }
    }

    private static List<ProcRankEntry> ReadList(BinaryReader br)
    {
        var list = new List<ProcRankEntry>();
        int n = br.ReadByte();
        if (n > 16) n = 16;
        for (int i = 0; i < n; i++)
        {
            string name = br.ReadString();
            double value = br.ReadDouble();
            double amount = br.ReadDouble();
            double cpu = br.ReadDouble();
            double gpu = br.ReadDouble();
            list.Add(new ProcRankEntry { Name = name, Value = value, Amount = amount, CpuPct = cpu, GpuPct = gpu });
        }
        return list;
    }

    private static void WriteList(BinaryWriter bw, List<ProcRankEntry> list)
    {
        int n = list == null ? 0 : Math.Min(16, list.Count);
        bw.Write((byte)n);
        for (int i = 0; i < n; i++)
        {
            var e = list[i];
            bw.Write(e?.Name ?? "");
            bw.Write(e?.Value ?? 0);
            bw.Write(e?.Amount ?? 0);
            bw.Write(e?.CpuPct ?? 0);
            bw.Write(e?.GpuPct ?? 0);
        }
    }

    public static void Save(List<ProcRankSample> snapshot)
    {
        if (snapshot == null || snapshot.Count == 0) return;
        try
        {
            string path = FilePath;
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
            using (var bw = new BinaryWriter(gz, Encoding.UTF8, true))
            {
                bw.Write(Magic);
                bw.Write(Version);
                bw.Write(DateTime.UtcNow.Ticks);
                bw.Write(snapshot.Count);
                foreach (var s in snapshot)
                {
                    bw.Write(s.Time.Ticks);
                    bw.Write(s.Dt);
                    WriteList(bw, s.Cpu);
                    WriteList(bw, s.Gpu);
                    WriteList(bw, s.Mem);
                    WriteList(bw, s.Disk);
                    WriteList(bw, s.Power);
                    WriteList(bw, s.Load);
                    WriteList(bw, s.Net);
                }
            }
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, path + ".bak");
                else File.Move(tmp, path);
            }
            catch
            {
                try { File.Move(tmp, path, true); } catch { }
            }
        }
        catch { }
    }
}
