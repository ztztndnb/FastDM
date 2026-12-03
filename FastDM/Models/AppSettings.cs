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
    public bool AutoStartBrowserDownloads { get; set; } = true;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool MonitorClipboard { get; set; } = true;
    public bool OrganizeByCategory { get; set; } = false;
    public bool DarkMode { get; set; } = false;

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
