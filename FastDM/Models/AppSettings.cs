using System.IO;
using System.Text.Json;

namespace FastDM.Models;

public sealed class AppSettings
{
    public string DefaultSaveDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    public int DefaultThreads { get; set; } = 8;
    public int MaxRetries { get; set; } = 5;
    public int TimeoutSeconds { get; set; } = 30;
    public int MaxConcurrentDownloads { get; set; } = 3;
    public int MaxGlobalSpeedKBps { get; set; } = 0; // 0 表示不限速

    public bool UseProxy { get; set; } = false;
    public string ProxyProtocol { get; set; } = "http"; // "http" 或 "socks5"
    public string ProxyHost { get; set; } = "127.0.0.1";
    public int ProxyPort { get; set; } = 7890;
    public string ProxyUsername { get; set; } = string.Empty;
    public string ProxyPassword { get; set; } = string.Empty;

    public bool EnableBrowserBridge { get; set; } = true;
    public int BridgePort { get; set; } = 16888;
    public string BridgeToken { get; set; } = string.Empty; // 留空则兼容无 Token 扩展；填写则强制校验 X-FastDM-Token
    public string BlockedSites { get; set; } = string.Empty; // 不接管下载的网站域名列表（逗号或换行分隔，支持子域名）
    public string BypassModifierKey { get; set; } = "Alt"; // 浏览器点击时按住该组合键临时绕过接管：Alt / Ctrl / Shift / Ctrl+Alt / Shift+Alt / Ctrl+Shift / None
    public bool AutoStartBrowserDownloads { get; set; } = true;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool MonitorClipboard { get; set; } = true;
    public bool OrganizeByCategory { get; set; } = false;
    public bool DarkMode { get; set; } = false;

    public string[] GetBlockedSiteList()
    {
        if (string.IsNullOrWhiteSpace(BlockedSites))
            return [];
        return BlockedSites
            .Split([',', ';', '\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim().ToLowerInvariant().TrimStart('.'))
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public bool IsSiteBlocked(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return false;
        var host = uri.Host.ToLowerInvariant();
        if (string.IsNullOrEmpty(host))
            return false;
        foreach (var rule in GetBlockedSiteList())
        {
            if (host == rule || host.EndsWith("." + rule, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public string GetNormalizedBypassKey()
    {
        var raw = (BypassModifierKey ?? string.Empty).Trim();
        return raw.ToLowerInvariant() switch
        {
            "alt" => "Alt",
            "ctrl" or "control" => "Ctrl",
            "shift" => "Shift",
            "ctrl+alt" or "alt+ctrl" => "Ctrl+Alt",
            "shift+alt" or "alt+shift" => "Shift+Alt",
            "ctrl+shift" or "shift+ctrl" => "Ctrl+Shift",
            "none" or "disabled" or "禁用" or "" => "None",
            _ => "Alt"
        };
    }

    public string? GetProxyAddress()
    {
        if (!UseProxy || ProxyPort is < 1 or > 65535)
            return null;
        var scheme = string.Equals(ProxyProtocol?.Trim(), "socks5", StringComparison.OrdinalIgnoreCase)
            ? "socks5"
            : "http";
        var host = string.IsNullOrWhiteSpace(ProxyHost) ? "127.0.0.1" : ProxyHost.Trim();
        return $"{scheme}://{host}:{ProxyPort}";
    }

    public static string GetDataDirectory()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FastDM");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string GetSettingsPath() => Path.Combine(GetDataDirectory(), "settings.json");

    public static AppSettings Load()
    {
        var path = GetSettingsPath();
        if (!File.Exists(path))
            return new AppSettings();
        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save()
    {
        var path = GetSettingsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
    }
}
