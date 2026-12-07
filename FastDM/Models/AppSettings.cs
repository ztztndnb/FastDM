using System.IO;
using System.Text.Json;
using FastDM.Core;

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

    public static bool TryResolveProxyPort(string? portText, int fallbackPort, bool useProxy, out int port)
    {
        bool validInput = int.TryParse((portText ?? string.Empty).Trim(), out int parsed) &&
                          parsed is >= 1 and <= 65535;
        if (validInput)
        {
            port = parsed;
            return true;
        }
        if (useProxy)
        {
            port = 0;
            return false;
        }
        port = fallbackPort is >= 1 and <= 65535 ? fallbackPort : 7890;
        return true;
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

    public static AppSettings Load(string? customPath = null)
    {
        var path = customPath ?? GetSettingsPath();
        if (!File.Exists(path))
            return new AppSettings();
        try
        {
            var json = File.ReadAllText(path);
            var settings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            settings.ProxyPassword = SecretProtector.Unprotect(settings.ProxyPassword);
            settings.BridgeToken = SecretProtector.Unprotect(settings.BridgeToken);
            return settings;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save(string? customPath = null)
    {
        var path = customPath ?? GetSettingsPath();
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var persisted = new AppSettings
        {
            DefaultSaveDirectory = DefaultSaveDirectory,
            DefaultThreads = DefaultThreads,
            MaxRetries = MaxRetries,
            TimeoutSeconds = TimeoutSeconds,
            MaxConcurrentDownloads = MaxConcurrentDownloads,
            MaxGlobalSpeedKBps = MaxGlobalSpeedKBps,
            UseProxy = UseProxy,
            ProxyProtocol = ProxyProtocol,
            ProxyHost = ProxyHost,
            ProxyPort = ProxyPort,
            ProxyUsername = ProxyUsername,
            ProxyPassword = SecretProtector.Protect(ProxyPassword),
            EnableBrowserBridge = EnableBrowserBridge,
            BridgePort = BridgePort,
            BridgeToken = SecretProtector.Protect(BridgeToken),
            BlockedSites = BlockedSites,
            BypassModifierKey = BypassModifierKey,
            AutoStartBrowserDownloads = AutoStartBrowserDownloads,
            MinimizeToTrayOnClose = MinimizeToTrayOnClose,
            MonitorClipboard = MonitorClipboard,
            OrganizeByCategory = OrganizeByCategory,
            DarkMode = DarkMode
        };

        var json = JsonSerializer.Serialize(persisted, new JsonSerializerOptions { WriteIndented = true });
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }
}
