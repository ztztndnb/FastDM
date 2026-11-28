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

    public bool UseProxy { get; set; } = false;
    public string ProxyHost { get; set; } = "127.0.0.1";
    public int ProxyPort { get; set; } = 7890;

    public bool EnableBrowserBridge { get; set; } = true;
    public int BridgePort { get; set; } = 16888;
    public bool AutoStartBrowserDownloads { get; set; } = true;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool MonitorClipboard { get; set; } = true;
    public bool OrganizeByCategory { get; set; } = false;

    public string? GetProxyAddress()
    {
        if (!UseProxy || ProxyPort is < 1 or > 65535)
            return null;
        var host = string.IsNullOrWhiteSpace(ProxyHost) ? "127.0.0.1" : ProxyHost.Trim();
        return $"http://{host}:{ProxyPort}";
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
