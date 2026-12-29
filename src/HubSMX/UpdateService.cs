using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HubSMX;

public sealed class UpdateCheckResult
{
    public bool Success;
    public bool UpdateAvailable;
    public string CurrentVersion = "";
    public string LatestVersion = "";
    public string ReleaseTitle = "";
    public string ReleaseNotes = "";
    public string ReleaseUrl = "";
    public string DownloadUrl = "";
    public long DownloadCount = -1;
    public string Error = "";
}

public static class UpdateService
{
    private const string DefaultApiUrl = "https://api.github.com/repos/sunmanxu/HubSMX/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/sunmanxu/HubSMX/releases";
    public const string RepoUrl = "https://github.com/sunmanxu/HubSMX";

    /// <summary>最近一次检查结果，供设置页直接复用。</summary>
    public static UpdateCheckResult LastResult { get; private set; }

    /// <summary>每次更新检查完成时触发（可能在后台线程）。</summary>
    public static event Action<UpdateCheckResult> Checked;

    private static UpdateCheckResult Done(UpdateCheckResult result)
    {
        LastResult = result;
        try { Checked?.Invoke(result); } catch { }
        return result;
    }

    public static string CurrentVersion
    {
        get
        {
            try
            {
                var v = typeof(UpdateService).Assembly.GetName().Version;
                return v != null ? v.ToString(3) : "1.0.2";
            }
            catch { return "1.0.2"; }
        }
    }

    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        string current = CurrentVersion;
        var result = new UpdateCheckResult { CurrentVersion = current, LatestVersion = current };
        try
        {
            string url = Environment.GetEnvironmentVariable("HUBSMX_UPDATE_URL");
            if (string.IsNullOrWhiteSpace(url)) url = DefaultApiUrl;

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "HubSMX-UpdateChecker");
            http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github+json");

            using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                // 仓库还没有发布过 Release，视为当前已是最新版
                result.Success = true;
                result.UpdateAvailable = false;
                return Done(result);
            }
            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString() : "";
            string latest = NormalizeVersion(tag);
            if (string.IsNullOrEmpty(latest)) latest = current;

            string title = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                ? n.GetString() : "";
            string body = root.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String
                ? b.GetString() : "";
            string html = root.TryGetProperty("html_url", out var h) && h.ValueKind == JsonValueKind.String
                ? h.GetString() : "";
            string download = html;
            long totalDownloads = 0;
            bool hasDownloadCount = false;
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assetsEl.EnumerateArray())
                {
                    try
                    {
                        string name = a.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String
                            ? an.GetString() : "";
                        string assetUrl = a.TryGetProperty("browser_download_url", out var au) && au.ValueKind == JsonValueKind.String
                            ? au.GetString() : "";
                        if (a.TryGetProperty("download_count", out var dc) && dc.TryGetInt64(out long count))
                        {
                            totalDownloads += Math.Max(0, count);
                            hasDownloadCount = true;
                        }
                        if (!string.IsNullOrEmpty(assetUrl) && name != null &&
                            name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                            download == html)
                        {
                            download = assetUrl;
                        }
                    }
                    catch { }
                }
            }

            result.Success = true;
            result.LatestVersion = latest;
            result.ReleaseTitle = title ?? "";
            result.ReleaseNotes = (body ?? "").Trim();
            result.ReleaseUrl = string.IsNullOrEmpty(html) ? ReleasesPageUrl : html;
            result.DownloadUrl = string.IsNullOrEmpty(download) ? result.ReleaseUrl : download;
            result.DownloadCount = hasDownloadCount ? totalDownloads : -1;
            result.UpdateAvailable = CompareVersions(latest, current) > 0;
            return Done(result);
        }
        catch (OperationCanceledException)
        {
            result.Error = "请求超时，请检查网络";
            return Done(result);
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
            return Done(result);
        }
    }

    private static string NormalizeVersion(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return "";
        string s = tag.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
        int cut = s.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut > 0) s = s.Substring(0, cut);
        return s;
    }

    private static int CompareVersions(string a, string b)
    {
        var va = Parse(a);
        var vb = Parse(b);
        if (va == null && vb == null) return 0;
        if (va == null) return -1;
        if (vb == null) return 1;
        int[] pa = { va.Major, va.Minor, Math.Max(0, va.Build) };
        int[] pb = { vb.Major, vb.Minor, Math.Max(0, vb.Build) };
        for (int i = 0; i < 3; i++)
        {
            if (pa[i] != pb[i]) return pa[i] > pb[i] ? 1 : -1;
        }
        return 0;
    }

    private static Version Parse(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
        return Version.TryParse(s, out var v) ? v : null;
    }
}