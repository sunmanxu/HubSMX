using System;
using System.Collections.Generic;
using System.IO;
using System.Net.NetworkInformation;
using System.Text.Json;

namespace HubSMX;

/// <summary>
/// 统计本机今日总上传/下载量（字节）。基于所有活动网卡的 IP 累计字节计数器差分，
/// 排除 Loopback/Tunnel；按本地日期零点自动清零，状态落盘到 %LOCALAPPDATA%\HubSMX\net-daily.json，
/// 同一天内重启会从上次保存的计数器继续累计。
/// </summary>
public static class DailyNetTracker
{
    private sealed class State
    {
        public string Date { get; set; } = "";
        public long SavedUtcTicks { get; set; }
        public ulong Up { get; set; }
        public ulong Down { get; set; }
        public Dictionary<string, ulong[]> Last { get; set; } = new();
    }

    private static readonly object Lock = new();
    private static State _state;
    private static bool _loaded;
    private static DateTime _lastSample = DateTime.MinValue;
    private static DateTime _lastSave = DateTime.MinValue;
    private static ulong _lastUp, _lastDown;
    private static bool _hasCounters;
    private static string _path;

    private static string StatePath
    {
        get
        {
            if (_path == null)
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HubSMX");
                _path = Path.Combine(dir, "net-daily.json");
            }
            return _path;
        }
    }

    private static string TodayKey() => DateTime.Now.ToString("yyyy-MM-dd");

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            var st = TryLoad(StatePath);
            if (st == null) st = TryLoad(StatePath + ".bak");
            if (st != null && st.Date == TodayKey())
            {
                st.Last ??= new();
                st.Date ??= "";
                _state = st;
                _hasCounters = true;
                return;
            }
        }
        catch { }
        _state = new State { Date = TodayKey() };
    }

    private static State TryLoad(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var st = JsonSerializer.Deserialize<State>(File.ReadAllText(path));
            if (st != null) st.Last ??= new();
            return st;
        }
        catch { return null; }
    }

    private static ulong AddSat(ulong a, ulong b)
    {
        ulong r = a + b;
        return r < a ? ulong.MaxValue : r;
    }

    private static void SaveLocked()
    {
        try
        {
            string path = StatePath;
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            _state.SavedUtcTicks = DateTime.UtcNow.Ticks;
            string json = JsonSerializer.Serialize(_state);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, path + ".bak");
                else File.Move(tmp, path);
            }
            catch
            {
                try { File.Move(tmp, path, true); } catch { }
            }
            _lastSave = DateTime.UtcNow;
        }
        catch { }
    }

    /// <summary>退出前立即落盘（强制结束来不及调用时，每次采样后会定期落盘兜底）。</summary>
    public static void Flush()
    {
        lock (Lock)
        {
            if (_state != null) SaveLocked();
        }
    }

    /// <summary>采样一次并返回今日累计上传/下载字节数；有活动网卡或已有累计值时返回 true。</summary>
    public static bool Sample(out ulong up, out ulong down)
    {
        lock (Lock)
        {
            EnsureLoaded();
            string today = TodayKey();
            if (_state.Date != today)
            {
                _state = new State { Date = today };
                _lastSample = DateTime.MinValue;
                _hasCounters = false;
                _lastUp = _lastDown = 0;
                SaveLocked();
            }
            var now = DateTime.UtcNow;
            if (_lastSample != DateTime.MinValue && (now - _lastSample).TotalSeconds < 0.9)
            {
                up = _lastUp;
                down = _lastDown;
                return _hasCounters;
            }

            var cur = new Dictionary<string, ulong[]>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    ulong sent = 0, recv = 0;
                    bool got = false;
                    try
                    {
                        var st = ni.GetIPStatistics();
                        if (st.BytesSent > 0) sent += (ulong)st.BytesSent;
                        if (st.BytesReceived > 0) recv += (ulong)st.BytesReceived;
                        got = true;
                    }
                    catch { }
                    if (got) cur[ni.Id] = new[] { sent, recv };
                }
            }
            catch { }

            _state.Last ??= new();
            foreach (var kv in cur)
            {
                if (_state.Last.TryGetValue(kv.Key, out var prev) && prev != null && prev.Length >= 2)
                {
                    // 计数器回退说明网卡重置/重连，本次只重建基线不累加
                    if (kv.Value[0] >= prev[0]) _state.Up = AddSat(_state.Up, kv.Value[0] - prev[0]);
                    if (kv.Value[1] >= prev[1]) _state.Down = AddSat(_state.Down, kv.Value[1] - prev[1]);
                }
            }
            _state.Last = cur;
            _lastSample = now;
            _hasCounters = cur.Count > 0 || _state.Up > 0 || _state.Down > 0;
            _lastUp = _state.Up;
            _lastDown = _state.Down;

            if (_lastSave == DateTime.MinValue || (now - _lastSave).TotalSeconds >= 5)
                SaveLocked();

            up = _state.Up;
            down = _state.Down;
            return _hasCounters;
        }
    }
}
