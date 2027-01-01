using System;
using System.IO;
using System.Text.Json;

namespace HubSMX;

public static class SettingsStore
{
    private static bool _legacyChecked;

    public static string DataDir
    {
        get
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string dir = Path.Combine(root, "HubSMX");
            Directory.CreateDirectory(dir);
            if (!_legacyChecked)
            {
                _legacyChecked = true;
                try
                {
                    // 从旧名 SMX Fan 迁移配置（新目录还没有配置时复制一次）
                    string newCfg = Path.Combine(dir, "settings.json");
                    string oldCfg = Path.Combine(root, "SMXFan", "settings.json");
                    if (!File.Exists(newCfg) && File.Exists(oldCfg)) File.Copy(oldCfg, newCfg);
                }
                catch
                {
                    // 迁移失败按默认配置启动
                }
            }
            return dir;
        }
    }

    public static string ConfigPath => Path.Combine(DataDir, "settings.json");
    public static string StatusPath => Path.Combine(DataDir, "status.json");
    public static string CmdPath => Path.Combine(DataDir, "cmd.json");
    public static string LogDir => Path.Combine(DataDir, "logs");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true
    };

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath), Options);
                if (cfg != null)
                {
                    cfg.Channels ??= new();
                    cfg.HiddenChannels ??= new();
                    cfg.TaskbarItems ??= new();
                    cfg.DashboardItems ??= new();
                    foreach (var cc in cfg.Channels.Values)
                    {
                        if (cc?.Points != null && cc.Points.Count >= 2)
                            cc.Points = CurveMath.Normalize(cc.Points);
                    }
                    return cfg;
                }
            }
        }
        catch
        {
            // 配置损坏时回到默认值
        }
        return new AppConfig();
    }

    public static void Save(AppConfig cfg)
    {
        try
        {
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(cfg, Options));
        }
        catch
        {
            // 写配置失败不影响主流程
        }
    }
}