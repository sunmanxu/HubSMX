using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HubSMX;

public sealed class DeltaAsset
{
    public string FromVersion = "";
    public string ToVersion = "";
    public string DownloadUrl = "";
    public string Digest = "";
    public long Size = 0;
}

public sealed class ReleaseInfo
{
    public string Version = "";
    public string Title = "";
    public string Body = "";
    public string ReleaseUrl = "";
    public string DownloadUrl = "";
    public string PublishedAt = "";
    public string PublishedDate = "";
    public string Digest = "";
    public long Size = 0;
    public bool Prerelease = false;
    public bool Draft = false;
    public string Channel => Prerelease ? "beta" : "stable";
    public long DownloadCount = -1;
    public List<DeltaAsset> Deltas = new();

    public string DownloadPath => UpdateService.GetDownloadPath(Version, DownloadUrl);
}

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
    public string DownloadDigest = "";
    public long DownloadSize = 0;
    public long DownloadCount = -1;
    public string Error = "";
    public ReleaseInfo LatestRelease;
    public List<ReleaseInfo> Releases = new();
    public bool UseDelta = false;
    public string DeltaFromVersion = "";
    public string DeltaToVersion = "";
}

public static class UpdateService
{
    private const string DefaultApiUrl = "https://api.github.com/repos/sunmanxu/HubSMX/releases?per_page=30";
    public const string ReleasesPageUrl = "https://github.com/sunmanxu/HubSMX/releases";
    public const string RepoUrl = "https://github.com/sunmanxu/HubSMX";

    /// <summary>最近一次检查结果，供设置页和更新内容窗口直接复用。</summary>
    public static UpdateCheckResult LastResult { get; private set; }

    public static bool IsDownloading { get; private set; }
    public static bool IsInstalling { get; private set; }
    public static double DownloadProgress { get; private set; }
    public static string DownloadError { get; private set; } = "";
    public static string DownloadedPath { get; private set; } = "";
    public static string DownloadedVersion { get; private set; } = "";
    public static bool DownloadedIsDelta { get; private set; }
    public static IReadOnlyList<string> PendingDeletes { get; private set; } = Array.Empty<string>();

    private static readonly object StateLock = new();
    private static DateTime _lastProgressRaised = DateTime.MinValue;

    /// <summary>每次更新检查完成时触发（可能在后台线程）。</summary>
    public static event Action<UpdateCheckResult> Checked;

    /// <summary>下载 / 安装状态变化时触发（可能在后台线程）。</summary>
    public static event Action StateChanged;

    private static void RaiseStateChanged()
    {
        try { StateChanged?.Invoke(); } catch { }
    }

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

    public static string GetUpdatesDirectory()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(root, "HubSMX", "updates");
    }

    private static string SafeVersion(string version)
    {
        string safeVersion = string.IsNullOrWhiteSpace(version) ? "latest" : version.Trim();
        foreach (char c in Path.GetInvalidFileNameChars())
            safeVersion = safeVersion.Replace(c, '_');
        return safeVersion;
    }

    public static string GetDownloadPath(string version, string downloadUrl = null)
    {
        string fileName = "HubSMX-v" + SafeVersion(version) + "-win-x64.zip";
        return Path.Combine(GetUpdatesDirectory(), fileName);
    }

    public static string GetDeltaDownloadPath(string fromVersion, string toVersion)
    {
        string fileName = "HubSMX-delta-v" + SafeVersion(fromVersion) + "-to-v" + SafeVersion(toVersion) + "-win-x64.zip";
        return Path.Combine(GetUpdatesDirectory(), fileName);
    }

    public static string GetDownloadPath(UpdateCheckResult r)
    {
        if (r == null) return "";
        return r.UseDelta
            ? GetDeltaDownloadPath(r.DeltaFromVersion, r.LatestVersion)
            : GetDownloadPath(r.LatestVersion, r.DownloadUrl);
    }

    public static bool IsDownloaded(UpdateCheckResult r)
    {
        return r != null && IsDownloaded(r.LatestRelease, r.DownloadDigest, r.DownloadSize, r.LatestVersion, r.UseDelta, r.DeltaFromVersion);
    }

    public static bool IsDownloaded(ReleaseInfo rel)
    {
        return rel != null && rel.DownloadUrl != null && IsDownloaded(rel, rel.Digest, rel.Size, rel.Version);
    }

    private static bool IsDownloaded(ReleaseInfo rel, string digest, long size, string version, bool isDelta = false, string fromVersion = null)
    {
        if (rel == null || string.IsNullOrEmpty(version)) return false;
        string path = isDelta
            ? GetDeltaDownloadPath(fromVersion, version)
            : GetDownloadPath(version, rel.DownloadUrl);
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= 0) return false;
            if (size > 0 && fi.Length != size) return false;
            if (!string.IsNullOrEmpty(digest) && !VerifySha256(path, digest)) return false;
            return true;
        }
        catch { return false; }
    }

    private static bool VerifySha256(string path, string expectedHex)
    {
        try
        {
            using var fs = File.OpenRead(path);
            byte[] hash = SHA256.HashData(fs);
            string actual = Convert.ToHexString(hash);
            return string.Equals(actual, NormalizeDigest(expectedHex), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string NormalizeDigest(string digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return "";
        string s = digest.Trim();
        int colon = s.IndexOf(':');
        if (colon >= 0) s = s.Substring(colon + 1);
        return s.Trim();
    }

    public static async Task<List<ReleaseInfo>> GetReleasesAsync(CancellationToken ct = default)
    {
        var cached = LastResult?.Releases;
        if (cached != null && cached.Count > 0) return cached;
        var r = await CheckAsync(ct).ConfigureAwait(false);
        return r?.Releases ?? new List<ReleaseInfo>();
    }

    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        string current = CurrentVersion;
        var result = new UpdateCheckResult { CurrentVersion = current, LatestVersion = current };
        try
        {
            string url = Environment.GetEnvironmentVariable("HUBSMX_UPDATE_URL");
            if (string.IsNullOrWhiteSpace(url)) url = DefaultApiUrl;

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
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

            var releases = new List<ReleaseInfo>();
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var rel = ParseRelease(item);
                    if (rel != null) releases.Add(rel);
                }
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var rel = ParseRelease(doc.RootElement);
                if (rel != null) releases.Add(rel);
            }

            result.Releases = releases
                .Where(x => !x.Draft && !x.Prerelease && !string.IsNullOrWhiteSpace(x.Version))
                .OrderByDescending(x => x.Version, Comparer<string>.Create(CompareVersionStrings))
                .ToList();

            // 若接口只返回了单个对象（例如自定义更新源），仍然把它当作可用版本
            if (result.Releases.Count == 0)
            {
                var fallback = releases.FirstOrDefault(x => !x.Draft && !string.IsNullOrWhiteSpace(x.Version));
                if (fallback != null) result.Releases.Add(fallback);
            }

            var latest = result.Releases.FirstOrDefault();
            result.Success = true;
            if (latest == null)
            {
                result.LatestVersion = current;
                result.UpdateAvailable = false;
                return Done(result);
            }

            result.LatestVersion = latest.Version;
            result.ReleaseTitle = latest.Title ?? "";
            result.ReleaseNotes = (latest.Body ?? "").Trim();
            result.ReleaseUrl = string.IsNullOrEmpty(latest.ReleaseUrl) ? ReleasesPageUrl : latest.ReleaseUrl;
            result.DownloadUrl = string.IsNullOrEmpty(latest.DownloadUrl) ? result.ReleaseUrl : latest.DownloadUrl;
            result.DownloadDigest = latest.Digest ?? "";
            result.DownloadSize = latest.Size;
            result.DownloadCount = latest.DownloadCount;
            result.LatestRelease = latest;
            result.UpdateAvailable = CompareVersions(latest.Version, current) > 0;
            if (result.UpdateAvailable)
            {
                var delta = latest.Deltas?.FirstOrDefault(d =>
                    !string.IsNullOrEmpty(d.DownloadUrl) &&
                    CompareVersions(d.FromVersion, current) == 0 &&
                    CompareVersions(d.ToVersion, latest.Version) == 0);
                if (delta != null)
                {
                    result.UseDelta = true;
                    result.DeltaFromVersion = current;
                    result.DeltaToVersion = latest.Version;
                    result.DownloadUrl = delta.DownloadUrl;
                    result.DownloadDigest = delta.Digest ?? "";
                    result.DownloadSize = delta.Size;
                }

                if (DownloadedVersion == latest.Version && File.Exists(GetDownloadPath(result)))
                {
                    // 保留上次已下载好的安装包（完整包或增量包）
                }
                else
                {
                    DownloadedVersion = "";
                    DownloadedPath = "";
                    DownloadedIsDelta = false;
                    PendingDeletes = Array.Empty<string>();
                    DownloadProgress = 0;
                    DownloadError = "";
                }
            }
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

    private static readonly Regex DeltaAssetRegex = new(
        @"^HubSMX-delta-v(?<from>\d+(?:\.\d+){1,3})-to-v(?<to>\d+(?:\.\d+){1,3})-win-x64\.zip$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static ReleaseInfo ParseRelease(JsonElement root)
    {
        try
        {
            string tag = root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString() : "";
            string latest = NormalizeVersion(tag);
            if (string.IsNullOrEmpty(latest)) return null;

            string title = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                ? n.GetString() : "";
            string body = root.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String
                ? b.GetString() : "";
            string html = root.TryGetProperty("html_url", out var h) && h.ValueKind == JsonValueKind.String
                ? h.GetString() : "";
            string published = root.TryGetProperty("published_at", out var p) && p.ValueKind == JsonValueKind.String
                ? p.GetString() : "";
            bool prerelease = root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True;
            bool draft = root.TryGetProperty("draft", out var dr) && dr.ValueKind == JsonValueKind.True;

            var rel = new ReleaseInfo
            {
                Version = latest,
                Title = title ?? "",
                Body = body ?? "",
                ReleaseUrl = string.IsNullOrEmpty(html) ? ReleasesPageUrl : html,
                PublishedAt = published ?? "",
                Prerelease = prerelease,
                Draft = draft,
                DownloadUrl = string.IsNullOrEmpty(html) ? ReleasesPageUrl : html,
                DownloadCount = 0
            };
            if (!string.IsNullOrEmpty(rel.PublishedAt) && DateTimeOffset.TryParse(rel.PublishedAt, out var dto))
                rel.PublishedDate = dto.ToLocalTime().ToString("yyyy-MM-dd");

            long totalDownloads = 0;
            bool hasDownloadCount = false;
            bool fullFound = false;
            string preferredFullName = "HubSMX-v" + latest + "-win-x64.zip";
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assetsEl.EnumerateArray())
                {
                    try
                    {
                        string name = a.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String
                            ? an.GetString() ?? "" : "";
                        string assetUrl = a.TryGetProperty("browser_download_url", out var au) && au.ValueKind == JsonValueKind.String
                            ? au.GetString() ?? "" : "";
                        long assetSize = 0;
                        if (a.TryGetProperty("size", out var sz) && sz.TryGetInt64(out long size))
                            assetSize = size;
                        string assetDigest = "";
                        if (a.TryGetProperty("digest", out var dg) && dg.ValueKind == JsonValueKind.String)
                            assetDigest = NormalizeDigest(dg.GetString());
                        if (a.TryGetProperty("download_count", out var dc) && dc.TryGetInt64(out long count))
                        {
                            totalDownloads += Math.Max(0, count);
                            hasDownloadCount = true;
                        }
                        if (string.IsNullOrEmpty(assetUrl) || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var deltaMatch = DeltaAssetRegex.Match(name);
                        if (deltaMatch.Success)
                        {
                            rel.Deltas.Add(new DeltaAsset
                            {
                                FromVersion = deltaMatch.Groups["from"].Value,
                                ToVersion = deltaMatch.Groups["to"].Value,
                                DownloadUrl = assetUrl,
                                Size = assetSize,
                                Digest = assetDigest
                            });
                            continue;
                        }

                        bool isFull = name.StartsWith("HubSMX-v", StringComparison.OrdinalIgnoreCase) &&
                                      name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase);
                        if (isFull && string.Equals(name, preferredFullName, StringComparison.OrdinalIgnoreCase))
                        {
                            rel.DownloadUrl = assetUrl;
                            rel.Size = assetSize;
                            rel.Digest = assetDigest;
                            fullFound = true;
                        }
                        else if (isFull && !fullFound)
                        {
                            rel.DownloadUrl = assetUrl;
                            rel.Size = assetSize;
                            rel.Digest = assetDigest;
                        }
                    }
                    catch { }
                }
            }
            rel.DownloadCount = hasDownloadCount ? totalDownloads : -1;
            return rel;
        }
        catch { return null; }
    }

    public static void SetDownloadError(string message)
    {
        DownloadError = message ?? "";
        IsInstalling = false;
        RaiseStateChanged();
    }

    public static async Task<bool> DownloadAsync(UpdateCheckResult r, CancellationToken ct = default)
    {
        if (r == null || !r.UpdateAvailable || string.IsNullOrWhiteSpace(r.DownloadUrl))
        {
            DownloadError = "没有可下载的更新包";
            RaiseStateChanged();
            return false;
        }
        if (IsDownloading) return false;
        if (IsDownloaded(r))
        {
            DownloadedPath = GetDownloadPath(r);
            DownloadedVersion = r.LatestVersion;
            DownloadedIsDelta = r.UseDelta;
            DownloadError = "";
            DownloadProgress = 1;
            RaiseStateChanged();
            return true;
        }

        string path = GetDownloadPath(r);
        string part = path + ".part";
        DownloadError = "";
        DownloadProgress = 0;
        DownloadedPath = "";
        DownloadedVersion = "";
        DownloadedIsDelta = false;
        PendingDeletes = Array.Empty<string>();
        IsDownloading = true;
        RaiseStateChanged();
        bool ok = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            try { if (File.Exists(part)) File.Delete(part); } catch { }

            using var handler = new HttpClientHandler { AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "HubSMX-UpdateChecker");
            using var resp = await http.GetAsync(r.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? r.DownloadSize;
            await using (var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
            {
                byte[] buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    if (total > 0)
                    {
                        double p = Math.Clamp((double)received / total, 0, 1);
                        var now = DateTime.UtcNow;
                        if (p >= 1 || p - DownloadProgress >= 0.01 || (now - _lastProgressRaised).TotalMilliseconds >= 250)
                        {
                            DownloadProgress = p;
                            _lastProgressRaised = now;
                            RaiseStateChanged();
                        }
                    }
                }
                DownloadProgress = 1;
            }

            if (!string.IsNullOrEmpty(r.DownloadDigest) && !VerifySha256(part, r.DownloadDigest))
            {
                try { File.Delete(part); } catch { }
                throw new InvalidOperationException(r.UseDelta ? "增量包 SHA256 校验失败" : "安装包 SHA256 校验失败");
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(part, path);
            DownloadedPath = path;
            DownloadedVersion = r.LatestVersion;
            DownloadedIsDelta = r.UseDelta;
            DownloadError = "";
            ok = true;
        }
        catch (OperationCanceledException)
        {
            DownloadError = "下载已取消";
        }
        catch (Exception ex)
        {
            DownloadError = ex.Message;
        }
        finally
        {
            IsDownloading = false;
            if (!ok)
            {
                try { if (File.Exists(part)) File.Delete(part); } catch { }
            }
            RaiseStateChanged();
        }
        return ok;
    }

    /// <summary>解压已下载的更新包，返回包含更新文件（完整包为 HubSMX.exe 所在目录，增量包为根目录）的目录。</summary>
    public static async Task<string> ExtractDownloadedAsync(UpdateCheckResult r, CancellationToken ct = default)
    {
        if (r == null || !IsDownloaded(r)) throw new InvalidOperationException("更新包尚未下载完成");
        string zipPath = GetDownloadPath(r);
        string staging = r.UseDelta
            ? Path.Combine(GetUpdatesDirectory(), "staging-delta-v" + SafeVersion(r.DeltaFromVersion) + "-to-v" + SafeVersion(r.LatestVersion))
            : Path.Combine(GetUpdatesDirectory(), "staging-v" + SafeVersion(r.LatestVersion));
        PendingDeletes = Array.Empty<string>();
        await Task.Run(() =>
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);
            ZipFile.ExtractToDirectory(zipPath, staging, true);
        }, ct).ConfigureAwait(false);

        if (r.UseDelta)
        {
            PendingDeletes = ReadAndValidateDeltaManifest(staging, r);
            return staging;
        }

        string appDir = FindAppDirectory(staging);
        if (string.IsNullOrEmpty(appDir))
            throw new InvalidOperationException("安装包中未找到 HubSMX.exe");
        return appDir;
    }

    private static IReadOnlyList<string> ReadAndValidateDeltaManifest(string staging, UpdateCheckResult r)
    {
        string manifestPath = Path.Combine(staging, "hubsmx-delta.json");
        if (!File.Exists(manifestPath))
            throw new InvalidOperationException("增量包缺少描述文件");

        var deletes = new List<string>();
        try
        {
            string json = File.ReadAllText(manifestPath);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            int schema = 0;
            if (root.TryGetProperty("schema", out var sc) && sc.TryGetInt32(out int sv)) schema = sv;
            if (schema != 1) throw new InvalidOperationException("增量包描述文件版本不受支持");
            string from = root.TryGetProperty("fromVersion", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() ?? "" : "";
            string to = root.TryGetProperty("toVersion", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
            if (CompareVersions(from, r.DeltaFromVersion) != 0 || CompareVersions(to, r.LatestVersion) != 0)
                throw new InvalidOperationException("增量包版本不匹配");
            if (root.TryGetProperty("deleted", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    string rel = NormalizeRelativePath(item.GetString());
                    if (!string.IsNullOrEmpty(rel)) deletes.Add(rel);
                }
            }
        }
        catch (InvalidOperationException) { throw; }
        catch
        {
            throw new InvalidOperationException("增量包描述文件格式错误");
        }

        try { File.Delete(manifestPath); } catch { }
        if (Directory.GetFiles(staging, "*", SearchOption.AllDirectories).Length == 0)
            throw new InvalidOperationException("增量包内容为空");
        return deletes;
    }

    private static string NormalizeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string p = path.Replace('\\', '/').Trim();
        while (p.StartsWith("./", StringComparison.Ordinal)) p = p.Substring(2);
        if (p.StartsWith("/", StringComparison.Ordinal) || p.Contains(":")) return null;
        var parts = p.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        foreach (string part in parts)
        {
            if (part == "." || part == "..") return null;
        }
        return string.Join("/", parts);
    }

    private static string FindAppDirectory(string root)
    {
        if (File.Exists(Path.Combine(root, "HubSMX.exe"))) return root;
        foreach (string dir in Directory.GetDirectories(root))
        {
            if (File.Exists(Path.Combine(dir, "HubSMX.exe"))) return dir;
        }
        return null;
    }

    /// <summary>写入并启动隐藏的更新脚本：等待当前进程退出后覆盖安装目录并重新启动。</summary>
    public static bool LaunchInstaller(string sourceDir, out string error)
    {
        error = "";
        try
        {
            if (string.IsNullOrEmpty(sourceDir) || !Directory.Exists(sourceDir))
            {
                error = "找不到已解压的更新文件";
                return false;
            }
            string installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string updatesDir = GetUpdatesDirectory();
            Directory.CreateDirectory(updatesDir);
            string scriptPath = Path.Combine(updatesDir, "apply-update.ps1");
            string logPath = Path.Combine(updatesDir, "install.log");
            int pid = Environment.ProcessId;
            var deleteLines = new StringBuilder();
            foreach (string rel in PendingDeletes ?? Array.Empty<string>())
            {
                string safeRel = NormalizeRelativePath(rel);
                if (string.IsNullOrEmpty(safeRel)) continue;
                string winRel = safeRel.Replace("/", "\\");
                deleteLines.AppendLine("$dp = Join-Path $target '" + PsQuote(winRel) + "'");
                deleteLines.AppendLine("if (Test-Path -LiteralPath $dp) { Remove-Item -LiteralPath $dp -Force }");
            }

            string script = @"$ErrorActionPreference = 'SilentlyContinue'
$waitPid = " + pid + @"
$source = '" + PsQuote(sourceDir) + @"'
$target = '" + PsQuote(installDir) + @"'
$exe = Join-Path $target 'HubSMX.exe'
$log = '" + PsQuote(logPath) + @"'
for ($i = 0; $i -lt 120; $i++) {
    $p = Get-Process -Id $waitPid -ErrorAction SilentlyContinue
    if (-not $p) { break }
    Start-Sleep -Milliseconds 500
}
Start-Sleep -Milliseconds 450
" + deleteLines + @"try {
    & robocopy $source $target /E /R:5 /W:1 /NFL /NDL /NJH /NJS /NP 2>&1 | Out-File -FilePath $log -Encoding utf8
    Add-Content -Path $log -Value ('robocopy exit=' + $LASTEXITCODE) -Encoding utf8
} catch {
    $_ | Out-File -FilePath $log -Append -Encoding utf8
}
if (Test-Path $exe) { Start-Process -FilePath $exe }
";
            File.WriteAllText(scriptPath, script, new UTF8Encoding(true));
            var psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + scriptPath + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
            };
            System.Diagnostics.Process.Start(psi);
            IsInstalling = true;
            RaiseStateChanged();
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string PsQuote(string s) => (s ?? "").Replace("'", "''");

    private static string NormalizeVersion(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return "";
        string s = tag.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
        int cut = s.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut > 0) s = s.Substring(0, cut);
        return s;
    }

    private static int CompareVersionStrings(string a, string b) => CompareVersions(a, b);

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
