using System.Windows;
using FastDM.Core;
using FastDM.Models;

namespace FastDM.Views;

public partial class RefreshUrlWindow : Window
{
    public string NewUrl { get; private set; } = string.Empty;
    public string? NewCookie { get; private set; }
    public string? NewReferer { get; private set; }
    public bool ResumeImmediately { get; private set; } = true;

    public RefreshUrlWindow(DownloadTaskItem task, string? suggestedUrl = null)
    {
        InitializeComponent();
        ThemeManager.ApplyWindowTitleBarTheme(this);
        TaskSummaryText.Text = $"任务：{task.FileName}  （已下载 {DownloadTaskItem.FormatBytes(task.DownloadedBytes)} / {task.TotalSizeDisplay}）";
        NewUrlBox.Text = !string.IsNullOrWhiteSpace(suggestedUrl) ? suggestedUrl : task.Url;
        if (task.ExtraHeaders.TryGetValue("Referer", out var referer))
            RefererBox.Text = referer;
        NewUrlBox.SelectAll();
        NewUrlBox.Focus();
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var url = NewUrlBox.Text.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            MessageBox.Show("请输入有效的 HTTP / HTTPS 下载地址。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        NewUrl = url;
        NewCookie = string.IsNullOrWhiteSpace(CookieBox.Text) ? null : CookieBox.Text.Trim();
        NewReferer = string.IsNullOrWhiteSpace(RefererBox.Text) ? null : RefererBox.Text.Trim();
        ResumeImmediately = ResumeNowCheck.IsChecked == true;
        DialogResult = true;
    }
}
