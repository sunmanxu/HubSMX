using System;
using System.Diagnostics;

namespace HubSMX;

public static class Autostart
{
    private const string TaskName = "HubSMX";

    public static bool IsEnabled()
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", $"/Query /TN \"{TaskName}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(4000);
            return p != null && p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool SetEnabled(bool enable)
    {
        try
        {
            if (enable)
            {
                string exe = Environment.ProcessPath ?? "";
                var psi = new ProcessStartInfo("schtasks.exe",
                    $"/Create /TN \"{TaskName}\" /TR \"\\\"{exe}\\\" --tray\" /SC ONLOGON /RL HIGHEST /F")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi);
                p?.WaitForExit(6000);
                return p != null && p.ExitCode == 0;
            }
            else
            {
                var psi = new ProcessStartInfo("schtasks.exe", $"/Delete /TN \"{TaskName}\" /F")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi);
                p?.WaitForExit(6000);
                return p != null && (p.ExitCode == 0 || p.ExitCode == 1);
            }
        }
        catch
        {
            return false;
        }
    }
}