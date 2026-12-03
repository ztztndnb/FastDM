using System.IO;
using System.Windows;
using System.Windows.Media;
using FastDM.Core;
using FastDM.Models;

namespace FastDM.Views;

public partial class HashVerifyWindow : Window
{
    private readonly string _filePath;
    private readonly CancellationTokenSource _cts = new();
    private FileHashResult? _result;

    public HashVerifyWindow(string filePath)
    {
        InitializeComponent();
        ThemeManager.ApplyWindowTitleBarTheme(this);
        _filePath = filePath;
        FileInfoText.Text = $"文件：{Path.GetFileName(filePath)}  ({filePath})";
        Loaded += HashVerifyWindow_Loaded;
        Closed += (_, _) => _cts.Cancel();
    }

    private async void HashVerifyWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var progress = new Progress<double>(p => HashProgressBar.Value = p);
            _result = await FileHashService.ComputeAsync(_filePath, progress, _cts.Token);
            Md5Box.Text = _result.Md5;
            Sha256Box.Text = _result.Sha256;
            FileInfoText.Text = $"文件：{Path.GetFileName(_filePath)}  |  大小：{DownloadTaskItem.FormatBytes(_result.FileSize)}";
            UpdateComparison();
        }
        catch (OperationCanceledException)
        {
            // 窗口关闭取消
        }
        catch (Exception ex)
        {
            Md5Box.Text = "计算失败";
            Sha256Box.Text = ex.Message;
        }
    }

    private void ExpectedHashBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        UpdateComparison();

    private void UpdateComparison()
    {
        if (_result is null)
        {
            CompareResultText.Text = "正在计算文件哈希，请稍候...";
            CompareResultText.Foreground = new SolidColorBrush(Color.FromRgb(96, 112, 128));
            return;
        }

        var matched = FileHashService.VerifyExpectedHash(_result, ExpectedHashBox.Text);
        if (matched is null)
        {
            CompareResultText.Text = "等待输入期望哈希值（自动识别 32 位 MD5 或 64 位 SHA-256）";
            CompareResultText.Foreground = new SolidColorBrush(Color.FromRgb(96, 112, 128));
        }
        else if (matched.Value)
        {
            CompareResultText.Text = "✅ 校验一致！文件完整无损。";
            CompareResultText.Foreground = new SolidColorBrush(Color.FromRgb(46, 125, 50));
        }
        else
        {
            CompareResultText.Text = "❌ 校验不匹配！文件可能已损坏或与官方版本不一致。";
            CompareResultText.Foreground = new SolidColorBrush(Color.FromRgb(198, 40, 40));
        }
    }

    private void CopyMd5_Click(object sender, RoutedEventArgs e)
    {
        if (_result is not null)
            Clipboard.SetText(_result.Md5);
    }

    private void CopySha256_Click(object sender, RoutedEventArgs e)
    {
        if (_result is not null)
            Clipboard.SetText(_result.Sha256);
    }
}
