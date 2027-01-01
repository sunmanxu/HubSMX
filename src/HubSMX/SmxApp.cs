using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace HubSMX;

public sealed class SmxApp : IDisposable
{
    private readonly AppConfig _cfg;
    private readonly FanService _svc;
    private readonly FlyoutWindow _win;
    private readonly TrayHost _tray;
    private TaskbarStrip _strip;
    private readonly EventWaitHandle _showEvent;
    private readonly EventWaitHandle _cmdEvent;
    private bool _exiting;

    public SmxApp(bool openPanel, EventWaitHandle showEvent, string shotPath = null, string shotPage = null)
    {
        _showEvent = showEvent;
        _cfg = SettingsStore.Load();
        _svc = new FanService(_cfg);
        _win = new FlyoutWindow(_svc, _cfg, () => SettingsStore.Save(_cfg), Exit);
        _tray = new TrayHost();
        _win.Notify = (title, msg) => _tray.Balloon(title, msg);
        AttachStrip(!string.IsNullOrEmpty(shotPath));
        Application.Current.Dispatcher.BeginInvoke(new Action(() => _strip?.ApplyVisibility()), DispatcherPriority.ApplicationIdle);
        // 隐藏状态下按间隔裁剪工作集：首次 ~10 秒，之后每 60 秒一次，避免常驻后台工作集回升
        Application.Current.Dispatcher.BeginInvoke(new Action(() =>
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            t.Tick += (_, __) =>
            {
                try
                {
                    t.Interval = TimeSpan.FromSeconds(60);
                    if (!_win.HasVisibleOverlay) MemoryTrim.TrimNow(true);
                }
                catch { }
            };
            t.Start();
        }), DispatcherPriority.ApplicationIdle);

        _tray.Hovered += () => Application.Current.Dispatcher.BeginInvoke(new Action(() => _win.NotifyTrayHover()), DispatcherPriority.Background);
        _tray.LeftClicked += () => Application.Current.Dispatcher.BeginInvoke(new Action(() => _win.ShowFlyout(true)));
        _tray.OpenRequested += () => Application.Current.Dispatcher.BeginInvoke(new Action(() => _win.ShowFlyout(true)));
        _tray.AllAutoRequested += () => Application.Current.Dispatcher.BeginInvoke(new Action(() =>
        {
            _svc.RestoreAllAuto();
            SettingsStore.Save(_cfg);
            _win.RefreshFromLatest(true);
        }));
        _tray.ExitRequested += () => Application.Current.Dispatcher.BeginInvoke(new Action(Exit));

        
        // 每次采样完成后：更新托盘动态温度图标 + 提示文字
        _svc.SnapshotReady += s => Application.Current.Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                _tray.SetTempIcon(s.CpuTemp, 70, 85);
                string cpu = s.CpuTemp.HasValue ? $"{s.CpuTemp.Value:0}℃" : "--";
                string gpu = s.GpuTemp.HasValue ? $"{s.GpuTemp.Value:0}℃" : "--";
                // 提示文字只用变化很慢的温度 + 模式标识（不再塞每 1.5 秒都变的 RPM），避免托盘提示被反复刷新
                string mode = s.BoostActive ? " · 全速加速" : "";
                _tray.SetTooltip($"CPU {cpu} · GPU {gpu}{mode}");
                _strip.Update(s, _svc);
            }
            catch { }
        }));

        // 系统睡眠/唤醒后重新接管
        try
        {
            SystemEvents.PowerModeChanged += (_, e) =>
            {
                if (e.Mode == PowerModes.Resume)
                {
                    try { Application.Current.Dispatcher.BeginInvoke(new Action(() => _svc.OnSystemResume())); } catch { }
                }
            };
        }
        catch { }

        // 命令行指令监听（--preset=xxx / --boost=分钟）
        try
        {
            _cmdEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\HubSMX.Cmd");
            var cmdThread = new Thread(() =>
            {
                while (true)
                {
                    bool signaled;
                    try { signaled = _cmdEvent.WaitOne(); } catch { break; }
                    if (!signaled) break;
                    try
                    {
                        string path = SettingsStore.CmdPath;
                        if (!File.Exists(path)) continue;
                        string json = File.ReadAllText(path);
                        try { File.Delete(path); } catch { }
                        using var doc = JsonDocument.Parse(json);
                        string preset = doc.RootElement.TryGetProperty("preset", out var p) ? p.GetString() : null;
                        int boost = doc.RootElement.TryGetProperty("boost", out var b) && b.TryGetInt32(out int bv) ? bv : -1;
                        bool exitReq = doc.RootElement.TryGetProperty("exit", out var ex) && ex.ValueKind == JsonValueKind.True;
                        Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (exitReq) { Exit(); return; }
                            if (!string.IsNullOrEmpty(preset)) _win.ApplyExternalPreset(preset);
                            if (boost >= 0)
                            {
                                if (boost == 0) _svc.CancelBoost(); else _svc.StartBoost(boost);
                                SettingsStore.Save(_cfg);
                                _win.RefreshFromLatest(true);
                            }
                        }));
                    }
                    catch { }
                }
            })
            { IsBackground = true, Name = "HubSMX.CmdListener" };
            cmdThread.Start();
        }
        catch { }

        string exe = Environment.ProcessPath ?? "";
        if (_cfg.TrayPromoted) TrayPromoter.SetPromoted(exe, true);

        if (_showEvent != null)
        {
            var th = new Thread(() =>
            {
                while (true)
                {
                    bool signaled;
                    try { signaled = _showEvent.WaitOne(); } catch { break; }
                    if (!signaled) break;
                    try { Application.Current.Dispatcher.BeginInvoke(new Action(() => _win.ShowFlyout(true))); }
                    catch { break; }
                }
            })
            { IsBackground = true, Name = "HubSMX.ShowListener" };
            th.Start();
        }

        if (openPanel)
        {
            Application.Current.Dispatcher.BeginInvoke(new Action(() => _win.ShowFlyout(true)), DispatcherPriority.ApplicationIdle);
        }

        // 每次启动/重新打开软件时自动检查一次更新；发现新版本才弹窗，失败或已是最新则静默
        if (string.IsNullOrEmpty(shotPath))
        {
            _ = StartAutoUpdateCheckAsync();
        }

        if (!string.IsNullOrEmpty(shotPath))
        {
            Application.Current.Dispatcher.BeginInvoke(new Action(() =>
            {
                _win.ShowFlyout(true);
                var t1 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
                t1.Tick += (_, __) =>
                {
                    t1.Stop();
                    try
                    {
                        if (string.Equals(shotPage, "update", StringComparison.OrdinalIgnoreCase))
                            UpdateDialog.Open(UpdateService.LastResult);
                        else
                            _win.DebugOpenPage(shotPage);
                    }
                    catch (Exception ex) { try { System.IO.File.WriteAllText(shotPath + ".pageerr", ex.ToString()); } catch { } }
                };
                t1.Start();
                var t2 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(7000) };
                t2.Tick += (_, __) =>
                {
                    t2.Stop();
                    try
                    {
                        if (string.Equals(shotPage, "update", StringComparison.OrdinalIgnoreCase) && UpdateDialog.Current != null)
                            UpdateDialog.Current.RenderToPng(shotPath);
                        else
                        {
                            try { _win.RefreshFromLatest(true); _win.UpdateLayout(); } catch { }
                            _win.RenderToPng(shotPath);
                        }
                    }
                    catch (Exception ex)
                    {
                        try { System.IO.File.WriteAllText(shotPath + ".err", ex.ToString()); } catch { }
                    }
                    try
                    {
                        var L = _svc.Latest;
                        string diag = $"now={DateTime.Now:HH:mm:ss.fff} ready={L?.Ready} err={L?.Error} snapTime={L?.Time:HH:mm:ss.fff} channels={L?.Channels?.Count} cpu={L?.CpuTemp} gpu={L?.GpuTemp} firstId={L?.Channels?.FirstOrDefault()?.Id} firstMode={L?.Channels?.FirstOrDefault()?.Mode} vis={_win.IsVisible} ticks={_win.UiTicks} uiErr={_win.LastUiError}";
                        System.IO.File.WriteAllText(shotPath + ".diag.txt", diag);
                    }
                    catch { }
                    Exit();
                };
                t2.Start();
            }), DispatcherPriority.ApplicationIdle);
        }
    }

    private async System.Threading.Tasks.Task StartAutoUpdateCheckAsync()
    {
        try
        {
            await System.Threading.Tasks.Task.Delay(2500).ConfigureAwait(false);
            if (_exiting) return;
            var r = await UpdateService.CheckAsync().ConfigureAwait(false);
            if (_exiting || r == null || !r.UpdateAvailable) return;
            // 自动下载并静默安装：校验通过后直接解压、覆盖安装并自动重启
            bool downloaded = await UpdateService.DownloadAsync(r).ConfigureAwait(false);
            if (!downloaded || _exiting) return;
            string source = await UpdateService.ExtractDownloadedAsync(r).ConfigureAwait(false);
            if (string.IsNullOrEmpty(source) || _exiting) return;
            if (!UpdateService.LaunchInstaller(source, out string err))
            {
                UpdateService.SetDownloadError("自动安装失败：" + err);
                LogUtil.WriteError("update", "自动安装失败：" + err);
                return;
            }
            await System.Threading.Tasks.Task.Delay(350).ConfigureAwait(false);
            if (_exiting) return;
            try { Application.Current?.Dispatcher.BeginInvoke(new Action(Exit)); } catch { }
        }
        catch { }
    }

    private void AttachStrip(bool forceOff)
    {
        var strip = new TaskbarStrip(_cfg, () => _win.NotifyTrayHover(), () => _win.ShowFlyout(true), forceOff);
        strip.RecreateRequested = () => Application.Current.Dispatcher.BeginInvoke(new Action(() =>
        {
            try { _strip?.CloseForExit(); } catch { }
            AttachStrip(forceOff);
            try { _strip?.ApplyVisibility(); } catch { }
        }));
        _strip = strip;
        _win.Strip = strip;
    }

    public void Exit()
    {
        if (_exiting) return;
        _exiting = true;
        try { SettingsStore.Save(_cfg); } catch { }
        try { _strip?.CloseForExit(); } catch { }
        try { _win.CloseForExit(); } catch { }
        try { _svc.Dispose(); } catch { }
        try { _tray.Dispose(); } catch { }
        try { Application.Current.Shutdown(); } catch { }
        Dispose();
    }

    public void Dispose()
    {
        try { _showEvent?.Dispose(); } catch { }
        try { _cmdEvent?.Dispose(); } catch { }
    }
}

public static class CliUtil
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(uint dwProcessId);

    private static void EnsureConsole()
    {
        try
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            if (!Console.IsOutputRedirected) AttachConsole(0xFFFFFFFF);
        }
        catch { }
    }

    public static int PrintStatus()
    {
        EnsureConsole();
        try
        {
            if (File.Exists(SettingsStore.StatusPath))
            {
                Console.Out.WriteLine(File.ReadAllText(SettingsStore.StatusPath));
                return 0;
            }
            Console.Out.WriteLine("HubSMX 未运行（没有状态文件）");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Out.WriteLine("读取状态失败：" + ex.Message);
            return 1;
        }
    }

    public static int SendExit()
    {
        EnsureConsole();
        try
        {
            using var ev = EventWaitHandle.OpenExisting("Local\\HubSMX.Cmd");
            var obj = new System.Collections.Generic.Dictionary<string, object> { ["exit"] = true };
            File.WriteAllText(SettingsStore.CmdPath, JsonSerializer.Serialize(obj));
            ev.Set();
            Console.Out.WriteLine("已发送退出指令");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Out.WriteLine("HubSMX 未运行或发送失败：" + ex.Message);
            return 1;
        }
    }

    public static int SendCommand(string preset, int? boost)
    {
        EnsureConsole();
        try
        {
            using var ev = EventWaitHandle.OpenExisting("Local\\HubSMX.Cmd");
            var obj = new System.Collections.Generic.Dictionary<string, object>();
            if (!string.IsNullOrEmpty(preset)) obj["preset"] = preset;
            if (boost.HasValue) obj["boost"] = boost.Value;
            File.WriteAllText(SettingsStore.CmdPath, JsonSerializer.Serialize(obj));
            ev.Set();
            Console.Out.WriteLine("已发送指令");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Out.WriteLine("HubSMX 未运行或发送失败：" + ex.Message);
            return 1;
        }
    }
}