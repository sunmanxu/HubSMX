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
    private DateTime _retryAtUtc = DateTime.MaxValue;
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
        if (on) { _retryAtUtc = DateTime.MinValue; Start(); }
        else Stop();
    }

    private static bool HasExitedSafe(Process p)
    {
        try { return p == null || p.HasExited; } catch { return true; }
    }

    private void CleanupProcessOnly()
    {
        var p = _pm;
        _pm = null;
        try
        {
            if (p != null && !HasExitedSafe(p))
            {
                try { p.Kill(true); } catch { }
                try { p.WaitForExit(300); } catch { }
            }
        }
        catch { }
        try { p?.Dispose(); } catch { }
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
        if (_running && _pm != null && !HasExitedSafe(_pm)) return;
        _running = false;
        CleanupProcessOnly();
        string pm = PresentMonPath();
        if (pm == null)
        {
            _retryAtUtc = DateTime.MaxValue;
            _current = new FpsSnapshot { Status = "缺少 PresentMon.exe" };
            return;
        }
        try
        {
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
            var proc = Process.Start(psi);
            if (proc == null)
            {
                _retryAtUtc = DateTime.UtcNow.AddSeconds(2);
                _current = new FpsSnapshot { Status = "PresentMon 启动失败" };
                return;
            }
            _pm = proc;
            _running = true;
            _retryAtUtc = DateTime.MaxValue;
            _current = new FpsSnapshot { Status = "等待帧数据…" };
            _reader = new Thread(() => ReadStdout(proc)) { IsBackground = true, Name = "HubSMX.FpsReader" };
            _reader.Start();
            _errReader = new Thread(() => ReadStderr(proc)) { IsBackground = true, Name = "HubSMX.FpsErr" };
            _errReader.Start();
            _calcTimer.Change(200, 250);
        }
        catch (Exception ex)
        {
            LogUtil.WriteErrorDedup("fps", "PresentMon 启动失败: " + ex.Message);
            _running = false;
            CleanupProcessOnly();
            _retryAtUtc = DateTime.UtcNow.AddSeconds(2);
            _current = new FpsSnapshot { Status = "FPS 不可用: " + ex.Message };
            try { _calcTimer.Change(250, 250); } catch { }
        }
    }

    private void Stop()
    {
        _want = false;
        _retryAtUtc = DateTime.MaxValue;
        try { _calcTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        _running = false;
        CleanupProcessOnly();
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

    private void ReadStderr(Process proc)
    {
        try
        {
            while (true)
            {
                string line = proc.StandardError.ReadLine();
                if (line == null || !ReferenceEquals(_pm, proc)) break;
            }
        }
        catch { }
    }

    private void ReadStdout(Process proc)
    {
        int pidCol = -1, msCol = -1;
        try
        {
            while (true)
            {
                string line = proc.StandardOutput.ReadLine();
                if (line == null) break;
                if (!ReferenceEquals(_pm, proc)) break;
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
        if (!_want) return;
        try
        {
            if (_running && _pm != null && HasExitedSafe(_pm))
            {
                _running = false;
                CleanupProcessOnly();
                _retryAtUtc = DateTime.UtcNow.AddSeconds(2);
                _current = new FpsSnapshot { Status = "等待帧数据…", Time = DateTime.Now };
                LogUtil.WriteErrorDedup("fps", "PresentMon 意外退出，正在自动重启");
            }
            if (!_running)
            {
                if (DateTime.UtcNow < _retryAtUtc) return;
                _retryAtUtc = DateTime.MinValue;
                Start();
                if (!_running) { _retryAtUtc = DateTime.UtcNow.AddSeconds(3); return; }
            }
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