using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace HubSMX;

public sealed class FpsSnapshot
{
    public double? Fps;
    public double? Low1;
    public string Process = "";
    public string Status = "未启动";
    public DateTime Time = DateTime.Now;
}

/// <summary>
/// 通过 PresentMon（ETW 帧呈现事件）读取前台程序实时 FPS 与 1% Low 帧。
/// PresentMon 以隐藏子进程运行，只通过 stdout 读 CSV；关闭悬浮看板时立即停止，空闲零开销。
/// </summary>
public sealed class FpsService : IDisposable
{
    private const string SessionName = "HubSMXOverlay";
    private readonly object _lock = new();
    private readonly Dictionary<int, FrameState> _frames = new();
    private readonly Dictionary<int, string> _pidNames = new();
    private readonly Timer _calcTimer;

    private sealed class FrameState
    {
        public readonly List<Sample> Samples = new();
        public DateTime LastSeen = DateTime.UtcNow;
    }

    private struct Sample
    {
        public DateTime At;
        public double Ms;
    }

    private Process _pm;
    private volatile bool _running;
    private volatile bool _want;
    private Thread _reader, _errReader;
    private FpsSnapshot _current = new();
    private FpsSnapshot _lastGood;
    private DateTime _lastGoodAtUtc;

    public FpsSnapshot Current => _current;

    public FpsService()
    {
        _calcTimer = new Timer(_ => Compute(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void SetEnabled(bool on)
    {
        _want = on;
        if (on) Start(); else Stop();
    }

    private string PresentMonPath()
    {
        string p = Path.Combine(AppContext.BaseDirectory, "Assets", "PresentMon.exe");
        if (File.Exists(p)) return p;
        p = Path.Combine(AppContext.BaseDirectory, "PresentMon.exe");
        return File.Exists(p) ? p : null;
    }

    private void Start()
    {
        if (_running) return;
        string pm = PresentMonPath();
        if (pm == null)
        {
            _current = new FpsSnapshot { Status = "缺少 PresentMon.exe" };
            return;
        }
        try
        {
            lock (_lock)
            {
                _frames.Clear();
                _pidNames.Clear();
                _lastGood = null;
                _lastGoodAtUtc = default;
            }
            var psi = new ProcessStartInfo
            {
                FileName = pm,
                Arguments = $"--output_stdout --no_console_stats --stop_existing_session --session_name {SessionName}",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            _pm = Process.Start(psi);
            if (_pm == null) { _current = new FpsSnapshot { Status = "PresentMon 启动失败" }; return; }
            _running = true;
            _current = new FpsSnapshot { Status = "等待帧数据…" };
            _reader = new Thread(ReadStdout) { IsBackground = true, Name = "HubSMX.FpsReader" };
            _reader.Start();
            _errReader = new Thread(ReadStderr) { IsBackground = true, Name = "HubSMX.FpsErr" };
            _errReader.Start();
            _calcTimer.Change(200, 250);
        }
        catch (Exception ex)
        {
            _running = false;
            _current = new FpsSnapshot { Status = "FPS 不可用: " + ex.Message };
        }
    }

    private void Stop()
    {
        try { _calcTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        _running = false;
        try
        {
            if (_pm != null && !_pm.HasExited)
            {
                try { _pm.Kill(true); } catch { }
                try { _pm.WaitForExit(500); } catch { }
            }
        }
        catch { }
        try { _pm?.Dispose(); } catch { }
        _pm = null;
        // 杀掉进程后清理可能残留的 ETW 会话，避免下次启动失败
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "logman.exe",
                Arguments = $"stop {SessionName} -ets",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            try { p?.WaitForExit(800); } catch { }
        }
        catch { }
        lock (_lock)
        {
            _frames.Clear();
            _pidNames.Clear();
            _lastGood = null;
            _lastGoodAtUtc = default;
        }
        _current = new FpsSnapshot { Status = "未开启" };
    }

    private void ReadStderr()
    {
        try
        {
            while (_running && _pm != null)
            {
                string line = _pm.StandardError.ReadLine();
                if (line == null) break;
            }
        }
        catch { }
    }

    private void ReadStdout()
    {
        int pidCol = -1, msCol = -1;
        try
        {
            while (_running && _pm != null)
            {
                string line = _pm.StandardOutput.ReadLine();
                if (line == null) break;
                if (line.Length == 0) continue;
                var cols = SplitCsv(line);
                if (pidCol < 0)
                {
                    for (int i = 0; i < cols.Count; i++)
                    {
                        string h = cols[i].Trim().Trim('\uFEFF');
                        if (h.Equals("ProcessID", StringComparison.OrdinalIgnoreCase)) pidCol = i;
                        if (h.Equals("MsBetweenPresents", StringComparison.OrdinalIgnoreCase)
                            || h.Equals("msBetweenPresents", StringComparison.OrdinalIgnoreCase)
                            || h.Equals("MsBetweenDisplayChange", StringComparison.OrdinalIgnoreCase))
                        {
                            if (msCol < 0 || h.Equals("MsBetweenPresents", StringComparison.OrdinalIgnoreCase)
                                || h.Equals("msBetweenPresents", StringComparison.OrdinalIgnoreCase))
                                msCol = i;
                        }
                    }
                    continue;
                }
                if (pidCol < 0 || msCol < 0 || cols.Count <= Math.Max(pidCol, msCol)) continue;
                if (!int.TryParse(cols[pidCol].Trim(), out int pid) || pid <= 0) continue;
                if (!double.TryParse(cols[msCol].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double ms)) continue;
                if (double.IsNaN(ms) || ms <= 0.05 || ms > 1500) continue;
                string app = cols.Count > 0 ? cols[0].Trim() : "";
                var now = DateTime.UtcNow;
                lock (_lock)
                {
                    if (!_frames.TryGetValue(pid, out var st))
                    {
                        st = new FrameState();
                        _frames[pid] = st;
                    }
                    st.LastSeen = now;
                    st.Samples.Add(new Sample { At = now, Ms = ms });
                    if (st.Samples.Count > 900)
                        st.Samples.RemoveRange(0, st.Samples.Count - 700);
                    if (!string.IsNullOrEmpty(app)) _pidNames[pid] = app;
                }
            }
        }
        catch { }
    }

    private static List<string> SplitCsv(string line)
    {
        var list = new List<string>(32);
        var sb = new StringBuilder();
        bool quote = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
            {
                if (quote && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else quote = !quote;
            }
            else if (c == ',' && !quote)
            {
                list.Add(sb.ToString());
                sb.Clear();
            }
            else sb.Append(c);
        }
        list.Add(sb.ToString());
        return list;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    private static readonly HashSet<string> IgnoreApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm.exe", "explorer.exe", "hubsmx.exe", "shellexperiencehost.exe", "searchhost.exe",
        "startmenuexperiencehost.exe", "textinputhost.exe", "lockapp.exe", "applicationframehost.exe",
        "systemsettings.exe", "searchapp.exe", "taskmgr.exe", "presentmon.exe"
    };

    private const double HoldSeconds = 2.0;

    private void Compute()
    {
        if (!_running) return;
        try
        {
            uint fgPid = 0;
            try
            {
                IntPtr h = GetForegroundWindow();
                if (h != IntPtr.Zero) GetWindowThreadProcessId(h, out fgPid);
            }
            catch { }
            var now = DateTime.UtcNow;
            int bestPid = 0;
            double bestScore = -1;
            var stale = new List<int>();
            lock (_lock)
            {
                foreach (var kv in _frames)
                {
                    var st = kv.Value;
                    st.Samples.RemoveAll(s => (now - s.At).TotalSeconds > 5.5);
                    if (st.Samples.Count == 0 && (now - st.LastSeen).TotalSeconds > 12) stale.Add(kv.Key);
                    if ((now - st.LastSeen).TotalSeconds > 2.0) continue;
                    string app = _pidNames.TryGetValue(kv.Key, out var nm) ? nm : "";
                    if (IgnoreApps.Contains(app) || kv.Key == Environment.ProcessId) continue;
                    int recent = 0;
                    for (int i = st.Samples.Count - 1; i >= 0 && (now - st.Samples[i].At).TotalSeconds <= 1.5; i--) recent++;
                    if (recent < 2) continue;
                    double score = recent + (kv.Key == fgPid ? 100000 : 0);
                    if (score > bestScore) { bestScore = score; bestPid = kv.Key; }
                }
                foreach (int id in stale) { _frames.Remove(id); _pidNames.Remove(id); }

                // 过场/加载/切界面时帧事件可能短暂断档：保留最近一次有效值 2 秒，避免看板瞬间闪成 "--"
                bool canHold = _lastGood != null && (now - _lastGoodAtUtc).TotalSeconds <= HoldSeconds;
                if (bestPid == 0)
                {
                    if (canHold)
                    {
                        _current = new FpsSnapshot
                        {
                            Fps = _lastGood.Fps,
                            Low1 = _lastGood.Low1,
                            Process = _lastGood.Process,
                            Status = "ok",
                            Time = DateTime.Now
                        };
                    }
                    else
                    {
                        _current = new FpsSnapshot { Status = "未检测到前台帧数据", Time = DateTime.Now };
                    }
                    return;
                }

                var fst = _frames[bestPid];
                List<Sample> window1 = fst.Samples.Where(s => (now - s.At).TotalSeconds <= 1.2).ToList();
                List<Sample> window5 = fst.Samples.Where(s => (now - s.At).TotalSeconds <= 5.0).ToList();
                double? fps = null, low = null;
                if (window1.Count >= 2)
                {
                    double avg = window1.Average(s => s.Ms);
                    if (avg > 0.1) fps = 1000.0 / avg;
                }
                if (window5.Count >= 10)
                {
                    var sorted = window5.Select(s => s.Ms).OrderByDescending(x => x).ToList();
                    int take = Math.Max(1, (int)Math.Ceiling(sorted.Count * 0.01));
                    double avgWorst = sorted.Take(take).Average();
                    if (avgWorst > 0.1) low = 1000.0 / avgWorst;
                }
                string pname = _pidNames.TryGetValue(bestPid, out var n2) ? n2 : "";
                bool sameProc = canHold && _lastGood != null &&
                                string.Equals(_lastGood.Process, pname, StringComparison.OrdinalIgnoreCase);
                if (sameProc)
                {
                    if (!fps.HasValue) fps = _lastGood.Fps;
                    if (!low.HasValue) low = _lastGood.Low1;
                }
                if (fps.HasValue)
                {
                    _lastGood = new FpsSnapshot
                    {
                        Fps = fps,
                        Low1 = low,
                        Process = pname,
                        Status = "ok",
                        Time = DateTime.Now
                    };
                    _lastGoodAtUtc = now;
                    _current = new FpsSnapshot
                    {
                        Fps = fps,
                        Low1 = low,
                        Process = pname,
                        Status = "ok",
                        Time = DateTime.Now
                    };
                }
                else if (sameProc)
                {
                    _current = new FpsSnapshot
                    {
                        Fps = _lastGood.Fps,
                        Low1 = _lastGood.Low1,
                        Process = pname,
                        Status = "ok",
                        Time = DateTime.Now
                    };
                }
                else
                {
                    _current = new FpsSnapshot { Status = "等待帧数据…", Process = pname, Time = DateTime.Now };
                }
            }
        }
        catch { }
    }

    public void Dispose()
    {
        try { _want = false; } catch { }
        Stop();
        try { _calcTimer.Dispose(); } catch { }
    }
}