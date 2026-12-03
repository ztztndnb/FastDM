using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FastDM.Core;
using FastDM.Models;
using Microsoft.Win32;

namespace FastDM.Views;

public partial class SettingsWindow : Window
{
    public AppSettings UpdatedSettings { get; private set; }
    private readonly bool _preserveDarkMode;
    private bool _isRecordingBypassKey;

    public SettingsWindow(AppSettings current)
    {
        InitializeComponent();
        ThemeManager.ApplyWindowTitleBarTheme(this);
        _preserveDarkMode = current.DarkMode;
        PreviewKeyDown += SettingsWindow_PreviewKeyDown;
        UpdatedSettings = new AppSettings
        {
            DefaultSaveDirectory = current.DefaultSaveDirectory,
            DefaultThreads = current.DefaultThreads,
            MaxConcurrentDownloads = current.MaxConcurrentDownloads,
            MaxRetries = current.MaxRetries,
            TimeoutSeconds = current.TimeoutSeconds,
            MaxGlobalSpeedKBps = current.MaxGlobalSpeedKBps,
            UseProxy = current.UseProxy,
            ProxyProtocol = current.ProxyProtocol,
            ProxyHost = current.ProxyHost,
            ProxyPort = current.ProxyPort,
            ProxyUsername = current.ProxyUsername,
            ProxyPassword = current.ProxyPassword,
            EnableBrowserBridge = current.EnableBrowserBridge,
            BridgePort = current.BridgePort,
            BridgeToken = current.BridgeToken,
            BlockedSites = current.BlockedSites,
            BypassModifierKey = current.BypassModifierKey,
            AutoStartBrowserDownloads = current.AutoStartBrowserDownloads,
            MinimizeToTrayOnClose = current.MinimizeToTrayOnClose,
            MonitorClipboard = current.MonitorClipboard,
            OrganizeByCategory = current.OrganizeByCategory
        };

        SaveDirBox.Text = current.DefaultSaveDirectory;
        ThreadsBox.Text = current.DefaultThreads.ToString();
        ConcurrentBox.Text = current.MaxConcurrentDownloads.ToString();
        RetriesBox.Text = current.MaxRetries.ToString();
        TimeoutBox.Text = current.TimeoutSeconds.ToString();
        MaxSpeedBox.Text = current.MaxGlobalSpeedKBps.ToString();

        UseProxyCheck.IsChecked = current.UseProxy;
        ProxyProtocolBox.SelectedIndex = string.Equals(current.ProxyProtocol, "socks5", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        ProxyHostBox.Text = current.ProxyHost;
        ProxyPortBox.Text = current.ProxyPort.ToString();
        ProxyUserBox.Text = current.ProxyUsername;
        ProxyPassBox.Password = current.ProxyPassword;

        BridgeEnableCheck.IsChecked = current.EnableBrowserBridge;
        BridgePortBox.Text = current.BridgePort.ToString();
        BridgeTokenBox.Text = current.BridgeToken;
        SelectBypassKeyTag(current.GetNormalizedBypassKey());
        BlockedSitesBox.Text = current.BlockedSites;
        AutoStartBrowserCheck.IsChecked = current.AutoStartBrowserDownloads;
        MinimizeToTrayCheck.IsChecked = current.MinimizeToTrayOnClose;
        MonitorClipboardCheck.IsChecked = current.MonitorClipboard;
        OrganizeByCategoryCheck.IsChecked = current.OrganizeByCategory;

        UpdateProxyFieldState();
    }

    private void ProxyCheck_Changed(object sender, RoutedEventArgs e) => UpdateProxyFieldState();

    private void UpdateProxyFieldState()
    {
        bool enabled = UseProxyCheck.IsChecked == true;
        ProxyProtocolBox.IsEnabled = enabled;
        ProxyHostBox.IsEnabled = enabled;
        ProxyPortBox.IsEnabled = enabled;
        ProxyUserBox.IsEnabled = enabled;
        ProxyPassBox.IsEnabled = enabled;
    }

    private void GenerateToken_Click(object sender, RoutedEventArgs e)
    {
        BridgeTokenBox.Text = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
    }

    private void SelectBypassKeyTag(string tag)
    {
        for (int i = 0; i < BypassKeyBox.Items.Count; i++)
        {
            if (BypassKeyBox.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                BypassKeyBox.SelectedIndex = i;
                return;
            }
        }
        BypassKeyBox.SelectedIndex = 0;
    }

    private void RecordBypassKey_Click(object sender, RoutedEventArgs e)
    {
        _isRecordingBypassKey = !_isRecordingBypassKey;
        RecordBypassKeyBtn.Content = _isRecordingBypassKey ? "请按下修饰键..." : "按键录制";
    }

    private void SettingsWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_isRecordingBypassKey)
            return;

        if (e.Key == Key.Escape)
        {
            _isRecordingBypassKey = false;
            RecordBypassKeyBtn.Content = "按键录制";
            e.Handled = true;
            return;
        }

        var mods = Keyboard.Modifiers;
        string? detected = mods switch
        {
            ModifierKeys.Control | ModifierKeys.Alt => "Ctrl+Alt",
            ModifierKeys.Shift | ModifierKeys.Alt => "Shift+Alt",
            ModifierKeys.Control | ModifierKeys.Shift => "Ctrl+Shift",
            ModifierKeys.Alt => "Alt",
            ModifierKeys.Control => "Ctrl",
            ModifierKeys.Shift => "Shift",
            _ => null
        };

        if (detected is not null)
        {
            SelectBypassKeyTag(detected);
            _isRecordingBypassKey = false;
            RecordBypassKeyBtn.Content = "按键录制";
            e.Handled = true;
        }
    }

    private void BrowseDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择默认下载目录",
            InitialDirectory = SaveDirBox.Text
        };
        if (dlg.ShowDialog() == true)
            SaveDirBox.Text = dlg.FolderName;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(ThreadsBox.Text.Trim(), out int threads) || threads is < 1 or > 64)
        {
            MessageBox.Show("默认线程数必须在 1-64 之间。", "错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!int.TryParse(ConcurrentBox.Text.Trim(), out int concurrent) || concurrent is < 1 or > 16)
        {
            MessageBox.Show("同时下载任务数必须在 1-16 之间。", "错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!int.TryParse(RetriesBox.Text.Trim(), out int retries) || retries is < 0 or > 50)
        {
            MessageBox.Show("断线重连次数必须在 0-50 之间。", "错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!int.TryParse(TimeoutBox.Text.Trim(), out int timeout) || timeout is < 5 or > 300)
        {
            MessageBox.Show("超时时间必须在 5-300 秒之间。", "错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!int.TryParse(MaxSpeedBox.Text.Trim(), out int maxSpeedKBps) || maxSpeedKBps < 0)
        {
            MessageBox.Show("全局限速必须为 >= 0 的整数（KB/s）。", "错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        int proxyPort = 7890;
        if (UseProxyCheck.IsChecked == true &&
            (!int.TryParse(ProxyPortBox.Text.Trim(), out proxyPort) || proxyPort is < 1 or > 65535))
        {
            MessageBox.Show("代理端口必须在 1-65535 之间。", "错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(BridgePortBox.Text.Trim(), out int bridgePort) || bridgePort is < 1 or > 65535)
        {
            MessageBox.Show("浏览器接管端口必须在 1-65535 之间。", "错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var selectedProto = (ProxyProtocolBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "http";
        var selectedBypassKey = (BypassKeyBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Alt";

        UpdatedSettings = new AppSettings
        {
            DefaultSaveDirectory = SaveDirBox.Text.Trim(),
            DefaultThreads = threads,
            MaxConcurrentDownloads = concurrent,
            MaxRetries = retries,
            TimeoutSeconds = timeout,
            MaxGlobalSpeedKBps = maxSpeedKBps,
            UseProxy = UseProxyCheck.IsChecked == true,
            ProxyProtocol = selectedProto,
            ProxyHost = string.IsNullOrWhiteSpace(ProxyHostBox.Text) ? "127.0.0.1" : ProxyHostBox.Text.Trim(),
            ProxyPort = proxyPort,
            ProxyUsername = ProxyUserBox.Text.Trim(),
            ProxyPassword = ProxyPassBox.Password,
            EnableBrowserBridge = BridgeEnableCheck.IsChecked == true,
            BridgePort = bridgePort,
            BridgeToken = BridgeTokenBox.Text.Trim(),
            BlockedSites = BlockedSitesBox.Text.Trim(),
            BypassModifierKey = selectedBypassKey,
            AutoStartBrowserDownloads = AutoStartBrowserCheck.IsChecked == true,
            MinimizeToTrayOnClose = MinimizeToTrayCheck.IsChecked == true,
            MonitorClipboard = MonitorClipboardCheck.IsChecked == true,
            OrganizeByCategory = OrganizeByCategoryCheck.IsChecked == true,
            DarkMode = _preserveDarkMode
        };

        DialogResult = true;
    }
}
