using System;
using System.IO;
using System.Threading;
using System.Windows;

namespace HubSMX;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        bool openPanel = Array.IndexOf(args, "--panel") >= 0;
        string shotPath = null, shotPage = null;
        string preset = null;
        int? boost = null;
        bool exitReq = Array.IndexOf(args, "--exit") >= 0;
        foreach (var a in args)
        {
            if (a.StartsWith("--shot=", StringComparison.OrdinalIgnoreCase)) shotPath = a.Substring("--shot=".Length);
            else if (a.StartsWith("--shot-page=", StringComparison.OrdinalIgnoreCase)) shotPage = a.Substring("--shot-page=".Length);
            else if (string.Equals(a, "--status", StringComparison.OrdinalIgnoreCase)) return CliUtil.PrintStatus();
            else if (a.StartsWith("--preset=", StringComparison.OrdinalIgnoreCase)) preset = a.Substring("--preset=".Length);
            else if (a.StartsWith("--boost=", StringComparison.OrdinalIgnoreCase) && int.TryParse(a.Substring("--boost=".Length), out int bm)) boost = bm;
        }
        if (exitReq) return CliUtil.SendExit();
        if (!string.IsNullOrEmpty(preset) || boost.HasValue)
            return CliUtil.SendCommand(preset, boost);

        using var mutex = new Mutex(true, "Local\\HubSMX.SingleInstance", out bool first);
        if (!first)
        {
            try
            {
                using var ev = EventWaitHandle.OpenExisting("Local\\HubSMX.Show");
                ev.Set();
            }
            catch { }
            return 0;
        }

        EventWaitHandle showEvent = null;
        try { showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\HubSMX.Show"); } catch { }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            try
            {
                File.AppendAllText(Path.Combine(SettingsStore.DataDir, "error.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {e.Exception}\n");
            }
            catch { }
            e.Handled = true;
        };

        try
        {
            _ = new SmxApp(openPanel, showEvent, shotPath, shotPage);
        }
        catch (Exception ex)
        {
            MessageBox.Show("HubSMX 启动失败：\n" + ex.Message, "HubSMX");
            return 1;
        }

        app.Run();
        return 0;
    }
}