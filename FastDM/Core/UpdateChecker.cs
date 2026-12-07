using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace FastDM.Core;

public sealed record UpdateCheckResult(
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string? AssetDownloadUrl,
    string? AssetFileName,
    string ReleaseNotes);

public sealed class UpdateChecker
{
    public const string DefaultLatestReleaseApi =
        "https://api.github.com/repos/ztztndnb/FastDM/releases/latest";

    public static string CurrentVersion
    {
        get
        {
            var raw = typeof(UpdateChecker).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                int plus = raw.IndexOf('+');
                return (plus >= 0 ? raw[..plus] : raw).Trim();
            }
            return "1.0.9.261207";
        }
    }

    public static int CompareVersions(string left, string right)
    {
        var a = ParseSegments(left);
        var b = ParseSegments(right);
        int len = Math.Max(a.Length, b.Length);
        for (int i = 0; i < len; i++)
        {
            long va = i < a.Length ? a[i] : 0;
            long vb = i < b.Length ? b[i] : 0;
            int cmp = va.CompareTo(vb);
            if (cmp != 0) return cmp;
        }
        return 0;
    }

    private static long[] ParseSegments(string version)
    {
        var trimmed = (version ?? string.Empty).Trim().TrimStart('v', 'V');
        int dash = trimmed.IndexOf('-');
        if (dash >= 0)
            trimmed = trimmed[..dash];
        int plus = trimmed.IndexOf('+');
        if (plus >= 0)
            trimmed = trimmed[..plus];

        if (string.IsNullOrWhiteSpace(trimmed))
            return [0];

        return trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(seg => long.TryParse(seg, out long val) ? val : 0L)
            .ToArray();
    }

    public async Task<UpdateCheckResult> CheckLatestReleaseAsync(
        string? proxyAddress = null,
        bool noProxy = false,
        string? currentVersionOverride = null,
        string apiUrl = DefaultLatestReleaseApi,
        CancellationToken ct = default,
        string? proxyUsername = null,
        string? proxyPassword = null)
    {
        var current = currentVersionOverride ?? CurrentVersion;
        using var client = DownloadEngine.CreateHttpClient(
            new EngineOptions(
                ProxyAddress: proxyAddress,
                ProxyUsername: proxyUsername,
                ProxyPassword: proxyPassword,
                NoProxy: noProxy,
                TimeoutSeconds: 15),
            maxConnections: 4);

        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(TimeSpan.FromSeconds(15));

        using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        req.Headers.TryAddWithoutValidation("User-Agent", $"FastDM/{current}");
        req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, reqCts.Token);
        resp.EnsureSuccessStatusCode();

        var json = await resp.Content.ReadAsStringAsync(reqCts.Token);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var tagName = root.TryGetProperty("tag_name", out var tagProp)
            ? (tagProp.GetString() ?? string.Empty).Trim()
            : string.Empty;
        var latestVersion = tagName.TrimStart('v', 'V');
        var htmlUrl = root.TryGetProperty("html_url", out var urlProp)
            ? (urlProp.GetString() ?? "https://github.com/ztztndnb/FastDM/releases")
            : "https://github.com/ztztndnb/FastDM/releases";
        var notes = root.TryGetProperty("body", out var bodyProp)
            ? (bodyProp.GetString() ?? string.Empty).Trim()
            : string.Empty;

        string? assetUrl = null;
        string? assetName = null;
        if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsProp.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nProp) ? nProp.GetString() : null;
                var dlUrl = asset.TryGetProperty("browser_download_url", out var dProp) ? dProp.GetString() : null;
                if (!string.IsNullOrWhiteSpace(name) &&
                    !string.IsNullOrWhiteSpace(dlUrl) &&
                    name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    assetName = name;
                    assetUrl = dlUrl;
                    break;
                }
            }
        }

        bool hasUpdate = !string.IsNullOrWhiteSpace(latestVersion) &&
                         CompareVersions(latestVersion, current) > 0;

        return new UpdateCheckResult(
            HasUpdate: hasUpdate,
            CurrentVersion: current,
            LatestVersion: latestVersion,
            ReleaseUrl: htmlUrl,
            AssetDownloadUrl: assetUrl,
            AssetFileName: assetName,
            ReleaseNotes: notes);
    }
}
