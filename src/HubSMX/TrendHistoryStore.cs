using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace HubSMX;

/// <summary>
/// 将走势图的时序数据（时间戳 + 数值）落盘到 %LOCALAPPDATA%\HubSMX\trend-history.bin，
/// 供程序重启/热更新后接续最近 1 小时的曲线。文件头带 UTC 保存时间戳与版本号，损坏时自动回退 .bak。
/// </summary>
public static class TrendHistoryStore
{
    private const uint Magic = 0x58534D48; // HSMX
    private const int Version = 1;

    public static string FilePath
    {
        get
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HubSMX");
            return Path.Combine(dir, "trend-history.bin");
        }
    }

    public static Dictionary<string, (DateTime[] Times, double[] Values)> Load(DateTime nowUtc, int keepMinutes)
    {
        var res = new Dictionary<string, (DateTime[], double[])>(StringComparer.Ordinal);
        string path = FilePath;
        if (!TryLoad(path, nowUtc, keepMinutes, res))
            TryLoad(path + ".bak", nowUtc, keepMinutes, res);
        return res;
    }

    private static bool TryLoad(string path, DateTime nowUtc, int keepMinutes,
        Dictionary<string, (DateTime[] Times, double[] Values)> res)
    {
        try
        {
            if (!File.Exists(path)) return false;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs, Encoding.UTF8, true);
            if (br.ReadUInt32() != Magic) return false;
            if (br.ReadInt32() != Version) return false;
            long savedTicks = br.ReadInt64();
            if (savedTicks <= 0) return false;
            // 时间戳仅用于校验文件有效性；实际以各数据点自己的时间戳为准
            _ = new DateTime(savedTicks, DateTimeKind.Utc);
            int seriesCount = br.ReadInt32();
            if (seriesCount <= 0 || seriesCount > 64) return false;
            var cut = nowUtc.AddMinutes(-keepMinutes);
            var future = nowUtc.AddMinutes(5);
            for (int s = 0; s < seriesCount; s++)
            {
                string key = br.ReadString();
                int n = br.ReadInt32();
                if (n < 0 || n > 20000) return false;
                var times = new List<DateTime>(n);
                var vals = new List<double>(n);
                for (int i = 0; i < n; i++)
                {
                    long ticks = br.ReadInt64();
                    double v = br.ReadDouble();
                    DateTime dt;
                    try { dt = new DateTime(ticks, DateTimeKind.Utc); }
                    catch { continue; }
                    if (dt < cut || dt > future) continue;
                    if (double.IsNaN(v) || double.IsInfinity(v)) continue;
                    times.Add(dt);
                    vals.Add(v);
                }
                if (times.Count > 0) res[key] = (times.ToArray(), vals.ToArray());
            }
            return res.Count > 0;
        }
        catch { return false; }
    }

    public static void Save(IReadOnlyDictionary<string, (DateTime[] Times, double[] Values)> data)
    {
        try
        {
            string path = FilePath;
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8, true))
            {
                bw.Write(Magic);
                bw.Write(Version);
                bw.Write(DateTime.UtcNow.Ticks);
                bw.Write(data.Count);
                foreach (var kv in data)
                {
                    var times = kv.Value.Times;
                    var vals = kv.Value.Values;
                    int n = Math.Min(times?.Length ?? 0, vals?.Length ?? 0);
                    bw.Write(kv.Key ?? "");
                    bw.Write(n);
                    for (int i = 0; i < n; i++)
                    {
                        bw.Write(times[i].Ticks);
                        bw.Write(vals[i]);
                    }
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
