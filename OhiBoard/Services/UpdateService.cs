using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OhiBoard.Models;

namespace OhiBoard.Services;

public enum OhiBoardEdition
{
    Installed = 0,
    Portable = 1,
    SingleFile = 2
}

public sealed record UpdateMirrorPreset(string Id, string DisplayName, string PrefixUrl, bool IsChinaMirror);

public sealed record MirrorProbeResult(
    string Id,
    string DisplayName,
    string PrefixUrl,
    bool Reachable,
    int LatencyMs,
    string StatusText);

public sealed class UpdateAssetInfo
{
    [JsonPropertyName("fileName")] public string FileName { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("sizeBytes")] public long SizeBytes { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
}

public sealed class UpdateManifest
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("tag")] public string Tag { get; set; } = "";
    [JsonPropertyName("publishedAt")] public string PublishedAt { get; set; } = "";
    [JsonPropertyName("releasePageUrl")] public string ReleasePageUrl { get; set; } = "";
    [JsonPropertyName("notes")] public string Notes { get; set; } = "";
    [JsonPropertyName("setup")] public UpdateAssetInfo? Setup { get; set; }
    [JsonPropertyName("portable")] public UpdateAssetInfo? Portable { get; set; }
    [JsonPropertyName("singleFile")] public UpdateAssetInfo? SingleFile { get; set; }
}

public sealed record UpdateCheckResult(
    bool Success,
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string SourceMirrorName,
    UpdateManifest? Manifest,
    UpdateAssetInfo? TargetAsset,
    string? ErrorMessage);

public sealed record UpdateDownloadProgress(
    long BytesReceived,
    long TotalBytes,
    double BytesPerSecond,
    string ActiveMirrorName,
    string StageText);

/// <summary>
/// China-network-optimized auto-updater for OhiBoard:
/// - Races / fails over across fast domestic CDN &amp; GitHub proxy mirrors for both manifest (update.json) &amp; binary download
/// - Supports automatic mirror speed probing, custom campus/private mirror URLs, SHA-256 verification, and HTML error page rejection
/// - Seamlessly updates Installed (Setup), Portable (ZIP preserving data\ &amp; plugins\), and SingleFile (.exe) editions!
/// </summary>
public static class UpdateService
{
    public const string RepoOwner = "HSzkuu";
    public const string RepoName = "OhiBoard";
    public const string RepoReleasesUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases";

    public static readonly IReadOnlyList<UpdateMirrorPreset> BuiltinMirrors =
    [
        new("ghproxy_com", "gh-proxy.com（国内加速 · 推荐）", "https://gh-proxy.com/", true),
        new("ghproxy_net", "ghproxy.net（国内加速）", "https://ghproxy.net/", true),
        new("ghfast", "ghfast.top（国内加速）", "https://ghfast.top/", true),
        new("mirror_ghproxy", "mirror.ghproxy.com（国内加速）", "https://mirror.ghproxy.com/", true),
        new("gh_llkk", "gh.llkk.cc（国内加速）", "https://gh.llkk.cc/", true),
        new("direct", "GitHub 官方直连", "", false)
    ];

    private static readonly (string Name, string Url)[] ManifestSources =
    [
        ("gh-proxy.com 镜像", $"https://gh-proxy.com/https://raw.githubusercontent.com/{RepoOwner}/{RepoName}/main/update.json"),
        ("ghproxy.net 镜像", $"https://ghproxy.net/https://raw.githubusercontent.com/{RepoOwner}/{RepoName}/main/update.json"),
        ("ghfast.top 镜像", $"https://ghfast.top/https://raw.githubusercontent.com/{RepoOwner}/{RepoName}/main/update.json"),
        ("GitHub Raw 直连", $"https://raw.githubusercontent.com/{RepoOwner}/{RepoName}/main/update.json"),
        ("jsDelivr Fastly CDN", $"https://fastly.jsdelivr.net/gh/{RepoOwner}/{RepoName}@main/update.json"),
        ("jsDelivr Cloudflare CDN", $"https://testingcf.jsdelivr.net/gh/{RepoOwner}/{RepoName}@main/update.json"),
        ("jsDelivr Gcore CDN", $"https://gcore.jsdelivr.net/gh/{RepoOwner}/{RepoName}@main/update.json")
    ];

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(15)
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("OhiBoard", CurrentVersionString));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        return client;
    }

    public static string CurrentVersionString
    {
        get
        {
            var asm = Assembly.GetExecutingAssembly();
            string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plus = info.IndexOf('+');
                if (plus > 0) info = info[..plus];
                return info.Trim().TrimStart('v', 'V');
            }
            var v = asm.GetName().Version;
            if (v == null) return "1.12.01-20261230";
            return $"{v.Major}.{v.Minor:00}.{Math.Max(0, v.Build):00}";
        }
    }

    public static OhiBoardEdition DetectCurrentEdition()
    {
        string root = AppSettings.InstallRootDir;
        if (File.Exists(Path.Combine(root, "Uninstall.exe")))
            return OhiBoardEdition.Installed;
        if (File.Exists(Path.Combine(root, "core", "OhiBoard.dll")))
            return OhiBoardEdition.Portable;
        return OhiBoardEdition.SingleFile;
    }

    public static string GetEditionDisplayName(OhiBoardEdition edition) => edition switch
    {
        OhiBoardEdition.Installed => "标准安装版",
        OhiBoardEdition.Portable => "绿色便携版",
        _ => "单文件独立版"
    };

    public static string UpdatesCacheDir
    {
        get
        {
            string dir = Path.Combine(AppSettings.UserDataRoot, "updates");
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    public static bool IsNewerVersion(string latest, string current)
    {
        if (!TryParseOhiVersion(latest, out var l) || !TryParseOhiVersion(current, out var c))
            return false;
        if (l.Major != c.Major) return l.Major > c.Major;
        if (l.Minor != c.Minor) return l.Minor > c.Minor;
        if (l.Patch != c.Patch) return l.Patch > c.Patch;
        return l.DateStamp > c.DateStamp;
    }

    /// <summary>
    /// Parses OhiBoard version format "x.xx.xx-YYYYMMDD" (as well as legacy "x.y.z").
    /// Segment 1: Major overhaul | Segment 2: Major feature | Segment 3: Bugfix / minor feature | Suffix: YYYYMMDD date.
    /// </summary>
    private static bool TryParseOhiVersion(string? raw, out (int Major, int Minor, int Patch, int DateStamp) ver)
    {
        ver = (0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string clean = raw.Trim().TrimStart('v', 'V');
        int plus = clean.IndexOf('+');
        if (plus > 0) clean = clean[..plus];

        int dateStamp = 0;
        int dash = clean.IndexOf('-');
        if (dash > 0)
        {
            string suffix = clean[(dash + 1)..].Trim();
            if (int.TryParse(suffix, out int parsedDate))
                dateStamp = parsedDate;
            clean = clean[..dash];
        }

        string[] parts = clean.Split('.');
        if (parts.Length < 2) return false;
        if (!int.TryParse(parts[0], out int major)) return false;
        if (!int.TryParse(parts[1], out int minor)) return false;
        int patch = (parts.Length >= 3 && int.TryParse(parts[2], out int p)) ? p : 0;
        ver = (major, minor, patch, dateStamp);
        return true;
    }

    public static List<(string Name, string Url, bool IsCdn)> BuildManifestCandidates(AppSettings settings)
    {
        var candidates = new List<(string Name, string Url, bool IsCdn)>();
        string mirrorId = (settings.UpdateMirrorId ?? "Auto").Trim();
        string custom = (settings.CustomUpdateMirrorUrl ?? "").Trim();
        string cacheBust = $"?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30}";
        string rawGithubUrl = $"https://raw.githubusercontent.com/{RepoOwner}/{RepoName}/main/update.json{cacheBust}";

        // 1. Custom mode: ONLY prioritize CustomUpdateMirrorUrl when user explicitly selected "custom"!
        if (string.Equals(mirrorId, "custom", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(custom))
            {
                if (custom.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    candidates.Add(("自定义更新源", custom, false));
                else
                    candidates.Add(("自定义镜像站", $"{NormalizeMirrorPrefix(custom)}https://raw.githubusercontent.com/{RepoOwner}/{RepoName}/main/update.json{cacheBust}", false));
            }
            candidates.Add(("GitHub Raw 直连", rawGithubUrl, false));
            return candidates;
        }

        // 2. GitHub Direct mode: strictly use GitHub Raw direct (and API fallback) — NEVER hijack with leftover custom URL or proxies!
        if (string.Equals(mirrorId, "direct", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add(("GitHub Raw 直连", rawGithubUrl, false));
            return candidates;
        }

        // 3. Pinned built-in mirror mode
        var pinned = BuiltinMirrors.FirstOrDefault(m => string.Equals(m.Id, mirrorId, StringComparison.OrdinalIgnoreCase));
        if (pinned != null && !string.IsNullOrEmpty(pinned.PrefixUrl))
        {
            candidates.Add((pinned.DisplayName, $"{pinned.PrefixUrl}https://raw.githubusercontent.com/{RepoOwner}/{RepoName}/main/update.json{cacheBust}", false));
        }

        // 4. Built-in China proxy & CDN manifest sources (real-time proxies first, CDNs as fallback)
        foreach (var (name, rawUrl) in ManifestSources)
        {
            bool isCdn = rawUrl.Contains("jsdelivr.net", StringComparison.OrdinalIgnoreCase);
            string urlWithBust = isCdn ? rawUrl : rawUrl + cacheBust;
            candidates.Add((name, urlWithBust, isCdn));
        }

        return candidates;
    }

    public static UpdateCheckResult? PickHighestVersionResult(IEnumerable<UpdateCheckResult> results)
    {
        UpdateCheckResult? best = null;
        foreach (var r in results)
        {
            if (!r.Success) continue;
            if (best == null)
            {
                best = r;
                continue;
            }
            if (IsNewerVersion(r.LatestVersion, best.LatestVersion))
            {
                best = r;
            }
        }
        return best;
    }

    /// <summary>
    /// Checks for updates using bounded concurrent multi-source racing + highest-version selection.
    /// Respects Direct/Custom/Pinned/Auto modes strictly and is immune to any single stale proxy cache.
    /// Completely asynchronous and off-UI-thread (zero impact on writing smoothness).
    /// </summary>
    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(AppSettings settings, CancellationToken ct = default)
    {
        string curVer = CurrentVersionString;
        var edition = DetectCurrentEdition();
        string mirrorId = (settings.UpdateMirrorId ?? "Auto").Trim();
        OhiBoardDebugLogger.Log("UPDATE", $"CheckForUpdates start current=v{curVer} edition={edition} mirror={mirrorId}");

        var allCandidates = BuildManifestCandidates(settings);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uniqueCandidates = new List<(string Name, string Url, bool IsCdn)>();
        foreach (var c in allCandidates)
        {
            if (seen.Add(c.Url)) uniqueCandidates.Add(c);
        }

        // Bounded overall timeout (8s) so update checks never hang indefinitely
        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        overallCts.CancelAfter(TimeSpan.FromSeconds(8.0));

        // Phase A: Race real-time sources concurrently (up to 4 at once) and pick the HIGHEST semantic version!
        // Prevents a single stale proxy mirror from prematurely returning "already up to date"!
        var realtimeSources = uniqueCandidates.Where(c => !c.IsCdn).Take(4).ToList();
        var validResults = new List<UpdateCheckResult>();

        if (realtimeSources.Count > 0)
        {
            var tasks = realtimeSources.Select(src => FetchSingleManifestAsync(src.Name, src.Url, curVer, edition, overallCts.Token)).ToList();
            var completed = await Task.WhenAll(tasks);
            foreach (var res in completed)
            {
                if (res != null && res.Success) validResults.Add(res);
            }

            var bestRealtime = PickHighestVersionResult(validResults);
            if (bestRealtime != null && (bestRealtime.HasUpdate || !string.Equals(mirrorId, "direct", StringComparison.OrdinalIgnoreCase)))
            {
                if (bestRealtime.HasUpdate || validResults.Count >= 2)
                {
                    OhiBoardDebugLogger.Log("UPDATE", $"Manifest OK via {bestRealtime.SourceMirrorName} (compared {validResults.Count} sources): latest=v{bestRealtime.LatestVersion} hasUpdate={bestRealtime.HasUpdate}");
                    return bestRealtime;
                }
            }
        }

        // Phase B: GitHub Releases API direct verification (especially authoritative for Direct mode or when only 1 proxy replied)
        var apiRes = await FetchGitHubApiReleaseAsync(curVer, edition, overallCts.Token);
        if (apiRes != null && apiRes.Success)
        {
            validResults.Add(apiRes);
            var bestWithApi = PickHighestVersionResult(validResults);
            if (bestWithApi != null)
            {
                OhiBoardDebugLogger.Log("UPDATE", $"Update check OK via {bestWithApi.SourceMirrorName}: latest=v{bestWithApi.LatestVersion} hasUpdate={bestWithApi.HasUpdate}");
                return bestWithApi;
            }
        }

        // Phase C: Remaining fallback sources (remaining proxies + jsDelivr CDNs) only if we still have no valid response
        if (validResults.Count == 0 && !overallCts.IsCancellationRequested)
        {
            var fallbackSources = uniqueCandidates.Skip(realtimeSources.Count).ToList();
            foreach (var src in fallbackSources)
            {
                var fb = await FetchSingleManifestAsync(src.Name, src.Url, curVer, edition, overallCts.Token);
                if (fb != null && fb.Success)
                {
                    validResults.Add(fb);
                    if (fb.HasUpdate) break;
                }
            }
        }

        var finalBest = PickHighestVersionResult(validResults);
        if (finalBest != null)
        {
            OhiBoardDebugLogger.Log("UPDATE", $"Manifest OK (fallback) via {finalBest.SourceMirrorName}: latest=v{finalBest.LatestVersion} hasUpdate={finalBest.HasUpdate}");
            return finalBest;
        }

        OhiBoardDebugLogger.Log("UPDATE", "CheckForUpdates failed across all mirrors.");
        return new UpdateCheckResult(
            false, false, curVer, curVer, "", null, null,
            "无法连接所有国内镜像站与 GitHub 更新源。请检查网络连接，或在下方填入可用的自定义镜像站地址。");
    }

    private static async Task<UpdateCheckResult?> FetchSingleManifestAsync(string name, string url, string curVer, OhiBoardEdition edition, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4.5));
            using var resp = await SharedHttp.GetAsync(url, HttpCompletionOption.ResponseContentRead, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            string body = (await resp.Content.ReadAsStringAsync(cts.Token)).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (string.IsNullOrWhiteSpace(body) || !body.StartsWith('{')) return null;

            var manifest = JsonSerializer.Deserialize<UpdateManifest>(body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (manifest != null && !string.IsNullOrWhiteSpace(manifest.Version))
            {
                var asset = SelectAssetForEdition(manifest, edition);
                string verStr = manifest.Version.TrimStart('v', 'V');
                bool hasUpdate = IsNewerVersion(verStr, curVer);
                return new UpdateCheckResult(true, hasUpdate, curVer, verStr, name, manifest, asset, null);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            OhiBoardDebugLogger.Log("UPDATE", $"Source '{name}' failed: {ex.GetType().Name}: {ex.Message}");
        }
        return null;
    }

    private static async Task<UpdateCheckResult?> FetchGitHubApiReleaseAsync(string curVer, OhiBoardEdition edition, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5.0));
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest");
            req.Headers.Accept.Clear();
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await SharedHttp.SendAsync(req, cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                string json = await resp.Content.ReadAsStringAsync(cts.Token);
                var manifest = ParseGitHubReleaseApi(json);
                if (manifest != null && !string.IsNullOrWhiteSpace(manifest.Version))
                {
                    var asset = SelectAssetForEdition(manifest, edition);
                    string verStr = manifest.Version.TrimStart('v', 'V');
                    bool hasUpdate = IsNewerVersion(verStr, curVer);
                    return new UpdateCheckResult(true, hasUpdate, curVer, verStr, "GitHub API 直连", manifest, asset, null);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            OhiBoardDebugLogger.Log("UPDATE", $"GitHub API fallback failed: {ex.GetType().Name}: {ex.Message}");
        }
        return null;
    }

    /// <summary>
    /// Concurrently measures latency of all built-in China mirrors (+ custom mirror if configured).
    /// </summary>
    public static async Task<List<MirrorProbeResult>> ProbeMirrorsAsync(AppSettings settings, CancellationToken ct = default)
    {
        var list = new List<UpdateMirrorPreset>();
        string custom = (settings.CustomUpdateMirrorUrl ?? "").Trim();
        if (!string.IsNullOrEmpty(custom) && !custom.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new UpdateMirrorPreset("custom", "自定义镜像站", NormalizeMirrorPrefix(custom), true));
        }
        list.AddRange(BuiltinMirrors);

        // Probe tiny raw README/update.json through each mirror to test real proxy forwarding speed
        const string probeTarget = $"https://raw.githubusercontent.com/{RepoOwner}/{RepoName}/main/README.md";

        var tasks = list.Select(async mirror =>
        {
            string url = BuildDownloadUrl(probeTarget, mirror.PrefixUrl);
            var sw = Stopwatch.StartNew();
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3.0));
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Range = new RangeHeaderValue(0, 64);
                using var resp = await SharedHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                sw.Stop();
                if ((int)resp.StatusCode >= 200 && (int)resp.StatusCode < 400)
                {
                    int ms = Math.Max(1, (int)sw.ElapsedMilliseconds);
                    return new MirrorProbeResult(mirror.Id, mirror.DisplayName, mirror.PrefixUrl, true, ms, $"{ms} ms");
                }
                return new MirrorProbeResult(mirror.Id, mirror.DisplayName, mirror.PrefixUrl, false, 9999, $"HTTP {(int)resp.StatusCode}");
            }
            catch
            {
                sw.Stop();
                return new MirrorProbeResult(mirror.Id, mirror.DisplayName, mirror.PrefixUrl, false, 9999, "超时/不可达");
            }
        }).ToArray();

        var results = (await Task.WhenAll(tasks))
            .OrderByDescending(r => r.Reachable)
            .ThenBy(r => r.LatencyMs)
            .ToList();

        OhiBoardDebugLogger.Log("UPDATE", "Mirror probe: " + string.Join(", ", results.Select(r => $"{r.Id}={r.StatusText}")));
        return results;
    }

    /// <summary>
    /// Downloads the update binary using fastest/selected China mirror with automatic failover and SHA-256 verification.
    /// </summary>
    public static async Task<(bool Success, string? LocalFilePath, string? UsedMirrorName, string? ErrorMessage)> DownloadUpdateAsync(
        UpdateAssetInfo asset,
        AppSettings settings,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(asset.Url))
            return (false, null, null, "更新清单缺少下载地址");

        // Build ordered mirror queue: selected or fastest-probed first, then remaining China mirrors, then Direct GitHub
        var mirrorOrder = new List<(string Name, string Prefix)>();
        string custom = (settings.CustomUpdateMirrorUrl ?? "").Trim();

        if (string.Equals(settings.UpdateMirrorId, "custom", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(custom) && !custom.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            mirrorOrder.Add(("自定义镜像站", NormalizeMirrorPrefix(custom)));
        }
        else if (string.Equals(settings.UpdateMirrorId, "Auto", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(settings.UpdateMirrorId))
        {
            progress?.Report(new UpdateDownloadProgress(0, asset.SizeBytes, 0, "自动测速", "正在并发测速国内镜像站，挑选最快节点..."));
            var probed = await ProbeMirrorsAsync(settings, ct);
            foreach (var p in probed.Where(x => x.Reachable))
                mirrorOrder.Add(($"{p.DisplayName} ({p.LatencyMs}ms)", p.PrefixUrl));
            // Also append any unprobed/timed-out mirrors as fallback just in case
            foreach (var m in BuiltinMirrors)
                if (!mirrorOrder.Any(x => string.Equals(x.Prefix, m.PrefixUrl, StringComparison.OrdinalIgnoreCase)))
                    mirrorOrder.Add((m.DisplayName, m.PrefixUrl));
        }
        else
        {
            var chosen = BuiltinMirrors.FirstOrDefault(m => string.Equals(m.Id, settings.UpdateMirrorId, StringComparison.OrdinalIgnoreCase));
            if (chosen != null)
                mirrorOrder.Add((chosen.DisplayName, chosen.PrefixUrl));
            if (!string.IsNullOrEmpty(custom) && !custom.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                mirrorOrder.Add(("自定义镜像站", NormalizeMirrorPrefix(custom)));
            foreach (var m in BuiltinMirrors)
                if (!mirrorOrder.Any(x => string.Equals(x.Prefix, m.PrefixUrl, StringComparison.OrdinalIgnoreCase)))
                    mirrorOrder.Add((m.DisplayName, m.PrefixUrl));
        }

        string safeFileName = string.IsNullOrWhiteSpace(asset.FileName)
            ? Path.GetFileName(new Uri(asset.Url).AbsolutePath)
            : asset.FileName;
        string finalPath = Path.Combine(UpdatesCacheDir, safeFileName);
        string tempPath = finalPath + ".downloading";

        string lastError = "所有镜像均下载失败";
        foreach (var (mirrorName, prefix) in mirrorOrder)
        {
            ct.ThrowIfCancellationRequested();
            string downloadUrl = BuildDownloadUrl(asset.Url, prefix);
            OhiBoardDebugLogger.Log("UPDATE", $"Trying download via {mirrorName}: {downloadUrl}");
            progress?.Report(new UpdateDownloadProgress(0, asset.SizeBytes, 0, mirrorName, $"正在连接 {mirrorName}..."));

            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(12));
                using var resp = await SharedHttp.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, connectCts.Token);
                if (!resp.IsSuccessStatusCode)
                {
                    lastError = $"{mirrorName} 返回 HTTP {(int)resp.StatusCode}";
                    continue;
                }

                // Reject mirror HTML error pages disguised as 200 OK!
                string? mediaType = resp.Content.Headers.ContentType?.MediaType;
                if (!string.IsNullOrEmpty(mediaType) && mediaType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
                {
                    lastError = $"{mirrorName} 返回了网页而非安装包，自动切换下一镜像";
                    continue;
                }

                long totalBytes = resp.Content.Headers.ContentLength ?? asset.SizeBytes;
                if (totalBytes > 0 && totalBytes < 512 * 1024 && asset.SizeBytes > 5 * 1024 * 1024)
                {
                    lastError = $"{mirrorName} 返回文件过小，自动切换下一镜像";
                    continue;
                }

                if (File.Exists(tempPath)) File.Delete(tempPath);

                await using (var netStream = await resp.Content.ReadAsStreamAsync(ct))
                await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                {
                    byte[] buf = new byte[81920];
                    long received = 0;
                    long lastBytes = 0;
                    var sw = Stopwatch.StartNew();
                    double lastReportSec = 0;

                    while (true)
                    {
                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        readCts.CancelAfter(TimeSpan.FromSeconds(25));
                        int n = await netStream.ReadAsync(buf.AsMemory(0, buf.Length), readCts.Token);
                        if (n <= 0) break;

                        await fs.WriteAsync(buf.AsMemory(0, n), ct);
                        received += n;

                        double nowSec = sw.Elapsed.TotalSeconds;
                        if (nowSec - lastReportSec >= 0.2 || received == totalBytes)
                        {
                            double dt = Math.Max(0.05, nowSec - lastReportSec);
                            double speed = (received - lastBytes) / dt;
                            lastBytes = received;
                            lastReportSec = nowSec;
                            progress?.Report(new UpdateDownloadProgress(received, totalBytes, speed, mirrorName, $"正在通过 {mirrorName} 下载..."));
                        }
                    }

                    if (received < 1024 * 1024 && asset.SizeBytes > 5 * 1024 * 1024)
                    {
                        lastError = $"{mirrorName} 下载不完整，自动切换下一镜像";
                        continue;
                    }
                }

                // Cryptographic SHA-256 verification (prevents tampered/corrupted mirror payloads!)
                if (!string.IsNullOrWhiteSpace(asset.Sha256))
                {
                    progress?.Report(new UpdateDownloadProgress(totalBytes, totalBytes, 0, mirrorName, "正在校验安装包 SHA-256 完整性..."));
                    string actualHash = await ComputeSha256Async(tempPath, ct);
                    if (!string.Equals(actualHash, asset.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        OhiBoardDebugLogger.Log("UPDATE", $"SHA-256 mismatch via {mirrorName}: expected={asset.Sha256} actual={actualHash}");
                        try { File.Delete(tempPath); } catch { }
                        lastError = $"{mirrorName} 校验失败（文件损坏），自动切换下一镜像";
                        continue;
                    }
                }

                if (File.Exists(finalPath)) File.Delete(finalPath);
                File.Move(tempPath, finalPath);
                OhiBoardDebugLogger.Log("UPDATE", $"Download OK via {mirrorName}: {finalPath}");
                return (true, finalPath, mirrorName, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                return (false, null, mirrorName, "已取消下载");
            }
            catch (Exception ex)
            {
                lastError = $"{mirrorName} 失败: {ex.Message}";
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        return (false, null, null, lastError);
    }

    /// <summary>
    /// Pre-stages a downloaded update silently in the background (e.g., extracts Portable ZIP ahead of time)
    /// so applying on restart is near-instant and requires ZERO external install wizard!
    /// </summary>
    public static async Task<(bool Success, string? StagedPath, string? ErrorMessage)> PrepareStagedUpdateAsync(
        string downloadedFilePath,
        OhiBoardEdition edition,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken ct = default)
    {
        try
        {
            if (!File.Exists(downloadedFilePath))
                return (false, null, "未找到已下载的更新文件");

            if (edition == OhiBoardEdition.Portable && downloadedFilePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report(new UpdateDownloadProgress(1, 1, 0, "", "正在静默准备更新文件..."));
                string stageDir = Path.Combine(UpdatesCacheDir, $"staged_{DateTime.Now:yyyyMMdd_HHmmss}");
                await Task.Run(() =>
                {
                    if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true);
                    System.IO.Compression.ZipFile.ExtractToDirectory(downloadedFilePath, stageDir);
                }, ct);
                try { File.Delete(downloadedFilePath); } catch { }
                return (true, stageDir, null);
            }

            return (true, downloadedFilePath, null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    /// <summary>
    /// Launches a 100% silent background updater (ZERO install wizard UI!) that waits for OhiBoard to exit,
    /// swaps program files while preserving data\ &amp; plugins\, and relaunches OhiBoard only if relaunchAfter=true.
    /// </summary>
    public static bool LaunchSilentUpdateHandoff(string stagedPath, OhiBoardEdition edition, bool relaunchAfter, out string? error)
    {
        error = null;
        try
        {
            int pid = Environment.ProcessId;
            string rootDir = AppSettings.InstallRootDir.TrimEnd('\\', '/');
            string currentExe = Environment.ProcessPath ?? Path.Combine(rootDir, "OhiBoard.exe");

            if (edition == OhiBoardEdition.Installed)
            {
                if (!File.Exists(stagedPath))
                {
                    error = "未找到更新包";
                    return false;
                }
                string relaunchFlag = relaunchAfter ? " --relaunch" : "";
                Process.Start(new ProcessStartInfo
                {
                    FileName = stagedPath,
                    Arguments = $"--silent-update --target \"{rootDir}\" --wait-pid {pid}{relaunchFlag}",
                    UseShellExecute = true
                });
                return true;
            }

            if (edition == OhiBoardEdition.Portable)
            {
                bool isDir = Directory.Exists(stagedPath);
                if (!isDir && !File.Exists(stagedPath))
                {
                    error = "未找到已准备的更新目录";
                    return false;
                }

                string scriptPath = Path.Combine(UpdatesCacheDir, "apply_portable_update.ps1");
                string stageDir = isDir ? stagedPath : Path.Combine(UpdatesCacheDir, $"stage_{DateTime.Now:yyyyMMdd_HHmmss}");
                string extractBlock = isDir ? "" : $@"
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (Test-Path '{EscapePs(stageDir)}') {{ Remove-Item '{EscapePs(stageDir)}' -Recurse -Force }}
[System.IO.Compression.ZipFile]::ExtractToDirectory('{EscapePs(stagedPath)}', '{EscapePs(stageDir)}')
Remove-Item '{EscapePs(stagedPath)}' -Force
";
                string relaunchLine = relaunchAfter
                    ? "Start-Process -FilePath (Join-Path $dstRoot 'OhiBoard.exe')"
                    : "";

                string ps = $@"
$ErrorActionPreference = 'SilentlyContinue'
$pidToWait = {pid}
for ($i = 0; $i -lt 80; $i++) {{
    if (-not (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue)) {{ break }}
    Start-Sleep -Milliseconds 250
}}
Stop-Process -Name 'OhiBoard','OhiDesktop' -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 350
{extractBlock}
$srcRoot = '{EscapePs(stageDir)}'
$sub = Get-ChildItem $srcRoot -Directory | Select-Object -First 1
if ($sub -and (Test-Path (Join-Path $sub.FullName 'OhiBoard.exe'))) {{ $srcRoot = $sub.FullName }}
$dstRoot = '{EscapePs(rootDir)}'
foreach ($d in @('core','libs','runtime','docs','service')) {{
    $s = Join-Path $srcRoot $d
    $t = Join-Path $dstRoot $d
    if (Test-Path $s) {{
        if (Test-Path $t) {{ Remove-Item $t -Recurse -Force }}
        Copy-Item $s $t -Recurse -Force
    }}
}}
foreach ($f in @('OhiBoard.exe','OhiDesktop.exe','使用说明-绿色便携版.txt')) {{
    $s = Join-Path $srcRoot $f
    if (Test-Path $s) {{ Copy-Item $s (Join-Path $dstRoot $f) -Force }}
}}
Remove-Item '{EscapePs(stageDir)}' -Recurse -Force
{relaunchLine}
";
                File.WriteAllText(scriptPath, ps, new UTF8Encoding(true));
                Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                return true;
            }

            // Single-File EXE silent atomic replacement
            if (!File.Exists(stagedPath))
            {
                error = "未找到已下载的新版本程序";
                return false;
            }
            string sfScript = Path.Combine(UpdatesCacheDir, "apply_singlefile_update.ps1");
            string sfRelaunch = relaunchAfter ? $"Start-Process -FilePath '{EscapePs(currentExe)}'" : "";
            string sfPs = $@"
$ErrorActionPreference = 'SilentlyContinue'
$pidToWait = {pid}
for ($i = 0; $i -lt 80; $i++) {{
    if (-not (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue)) {{ break }}
    Start-Sleep -Milliseconds 250
}}
Start-Sleep -Milliseconds 350
Copy-Item '{EscapePs(stagedPath)}' '{EscapePs(currentExe)}' -Force
Remove-Item '{EscapePs(stagedPath)}' -Force
{sfRelaunch}
";
            File.WriteAllText(sfScript, sfPs, new UTF8Encoding(true));
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{sfScript}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static string BuildDownloadUrl(string rawGitHubUrl, string mirrorPrefix)
    {
        if (string.IsNullOrWhiteSpace(mirrorPrefix)) return rawGitHubUrl;
        string p = NormalizeMirrorPrefix(mirrorPrefix);
        // If user already supplied a full direct non-GitHub URL inside manifest, don't double-proxy it
        if (!rawGitHubUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) &&
            !rawGitHubUrl.StartsWith("https://raw.githubusercontent.com/", StringComparison.OrdinalIgnoreCase))
        {
            return rawGitHubUrl;
        }
        return p + rawGitHubUrl;
    }

    private static string NormalizeMirrorPrefix(string prefix)
    {
        string p = prefix.Trim();
        if (!p.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !p.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            p = "https://" + p;
        }
        if (!p.EndsWith('/')) p += "/";
        return p;
    }

    private static string EscapePs(string s) => s.Replace("'", "''");

    private static UpdateAssetInfo? SelectAssetForEdition(UpdateManifest manifest, OhiBoardEdition edition) => edition switch
    {
        OhiBoardEdition.Installed => manifest.Setup ?? manifest.Portable ?? manifest.SingleFile,
        OhiBoardEdition.Portable => manifest.Portable ?? manifest.Setup ?? manifest.SingleFile,
        _ => manifest.SingleFile ?? manifest.Portable ?? manifest.Setup
    };

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        using var sha = SHA256.Create();
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        byte[] hash = await sha.ComputeHashAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static UpdateManifest? ParseGitHubReleaseApi(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string tag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
        if (string.IsNullOrWhiteSpace(tag)) return null;

        var manifest = new UpdateManifest
        {
            Tag = tag,
            Version = tag.TrimStart('v', 'V'),
            PublishedAt = root.TryGetProperty("published_at", out var pubEl) ? (pubEl.GetString() ?? "") : "",
            ReleasePageUrl = root.TryGetProperty("html_url", out var urlEl) ? (urlEl.GetString() ?? RepoReleasesUrl) : RepoReleasesUrl,
            Notes = root.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? "") : ""
        };

        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in assetsEl.EnumerateArray())
            {
                string name = a.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                string dl = a.TryGetProperty("browser_download_url", out var dEl) ? (dEl.GetString() ?? "") : "";
                long size = a.TryGetProperty("size", out var sEl) ? sEl.GetInt64() : 0;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(dl)) continue;

                var info = new UpdateAssetInfo { FileName = name, Url = dl, SizeBytes = size };
                if (name.Contains("Setup", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    manifest.Setup = info;
                else if (name.Contains("Portable", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    manifest.Portable = info;
                else if (name.Contains("SingleFile", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    manifest.SingleFile = info;
            }
        }
        return manifest;
    }
}
