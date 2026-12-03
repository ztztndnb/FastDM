using System.Windows;
using FastDM.Core;
using FastDM.Models;
using Microsoft.Win32;

namespace FastDM.Views;

public partial class AddDownloadWindow : Window
{
    public string DownloadUrl { get; private set; } = string.Empty;
    public string SaveDirectory { get; private set; } = string.Empty;
    public string? CustomFileName { get; private set; }
    public int ThreadCount { get; private set; } = 8;
    public bool StartImmediately { get; private set; } = true;

    public AddDownloadWindow(AppSettings settings, string? initialUrl = null, string? initialFileName = null)
    {
        InitializeComponent();
        ThemeManager.ApplyWindowTitleBarTheme(this);
        UrlBox.Text = initialUrl ?? string.Empty;
        FileNameBox.Text = initialFileName ?? string.Empty;
        SaveDirBox.Text = settings.DefaultSaveDirectory;
        ThreadsBox.Text = settings.DefaultThreads.ToString();
        UrlBox.Focus();
    }

    private void BrowseDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择下载保存目录",
            InitialDirectory = SaveDirBox.Text
        };
        if (dlg.ShowDialog() == true)
            SaveDirBox.Text = dlg.FolderName;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var url = UrlBox.Text.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            MessageBox.Show("请输入有效的 HTTP / HTTPS 下载地址。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(ThreadsBox.Text.Trim(), out int threads) || threads < 1 || threads > 64)
        {
            MessageBox.Show("线程数必须为 1 到 64 之间的整数。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        DownloadUrl = url;
        SaveDirectory = SaveDirBox.Text.Trim();
        CustomFileName = string.IsNullOrWhiteSpace(FileNameBox.Text) ? null : FileNameBox.Text.Trim();
        ThreadCount = threads;
        StartImmediately = StartNowCheck.IsChecked == true;
        DialogResult = true;
    }
}
