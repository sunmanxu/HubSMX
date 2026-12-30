using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace HubSMX;

/// <summary>把底层驱动/异常文本翻译成状态栏可直接展示的简短中文原因。</summary>
public static class ErrorText
{
    public static string Friendly(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        string l = s.ToLowerInvariant();
        if (l.Contains("access") && (l.Contains("denied") || l.Contains("deny")) ||
            l.Contains("拒绝访问") || l.Contains("权限不足") || l.Contains("unauthorized"))
            return "权限不足，无法读取传感器（请以管理员身份运行）";
        if (l.Contains("timeout") || l.Contains("timed out") || l.Contains("超时"))
            return "传感器读取超时，稍后自动重试";
        if (l.Contains("not found") || l.Contains("no such") || l.Contains("找不到") || l.Contains("does not exist"))
            return "未找到对应传感器或驱动";
        if (l.Contains("unavailable") || l.Contains("not ready") || l.Contains("busy") || l.Contains("占用") || l.Contains("正在使用"))
            return "设备暂时不可用或被其他程序占用";
        if (l.Contains("driver") || l.Contains("winring") || l.Contains("lhm") || l.Contains("驱动"))
            return "传感器驱动未加载或与当前系统不兼容";
        if (l.Contains("disconnected") || l.Contains("offline") || l.Contains("掉线") || l.Contains("断开"))
            return "硬件设备已断开或掉线";
        if (l.Contains("unsupported") || l.Contains("not supported") || l.Contains("不支持"))
            return "当前硬件不支持此项读取";
        return s.Length > 64 ? s.Substring(0, 64).TrimEnd() + "…" : s;
    }
}

/// <summary>带轮转的错误日志与旧 CSV 清理，避免日志无限增长。</summary>
public static class LogUtil
{
    private const long MaxLogBytes = 512 * 1024;
    private const int KeepArchives = 2;
    private static readonly object Sync = new();
    private static string _lastDedupKey = "";
    private static DateTime _lastDedupAt = DateTime.MinValue;

    public static string ErrorLogPath => Path.Combine(SettingsStore.DataDir, "error.log");

    public static void WriteError(string context, Exception ex)
        => WriteRaw($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{context}] {ex}\n");

    public static void WriteError(string context, string message)
        => WriteRaw($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{context}] {message}\n");

    /// <summary>同一类错误 60 秒内只落盘一次，防止传感器轮询异常把日志刷爆。</summary>
    public static void WriteErrorDedup(string context, string message)
    {
        string key = context + "|" + message;
        lock (Sync)
        {
            if (key == _lastDedupKey && (DateTime.UtcNow - _lastDedupAt).TotalSeconds < 60) return;
            _lastDedupKey = key;
            _lastDedupAt = DateTime.UtcNow;
        }
        WriteRaw($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{context}] {message}\n");
    }

    private static void WriteRaw(string line)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(SettingsStore.DataDir);
                string path = ErrorLogPath;
                try
                {
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.Length >= MaxLogBytes)
                    {
                        for (int i = KeepArchives; i >= 1; i--)
                        {
                            string dst = path + "." + i;
                            string src = i == 1 ? path : path + "." + (i - 1);
                            if (!File.Exists(src)) continue;
                            if (File.Exists(dst)) File.Delete(dst);
                            File.Move(src, dst);
                        }
                    }
                }
                catch { }
                File.AppendAllText(path, line);
            }
        }
        catch { }
    }

    }