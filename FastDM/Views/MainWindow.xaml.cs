using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using FastDM.Core;
using FastDM.Models;

namespace FastDM.Views;

public partial class MainWindow : Window
{
    private readonly DownloadManager _manager;
    private readonly BridgeServer _bridgeServer;
    private readonly ICollectionView _taskView;
    private readonly DispatcherTimer _uiTimer;
    private readonly TrayIconService _trayIcon;
    private readonly HashSet<string> _notifiedCompletedIds = new();
    private string _currentFilterTag = "All";
    private bool _isRealExit;
    private bool _shownTrayTipOnce;

    public MainWindow()
    {
        InitializeComponent();
        Title = $"FastDM v{UpdateChecker.CurrentVersion} - 高性能多线程下载器 (IDM 风格)";

        _manager = new DownloadManager();
        foreach (var existing in _manager.Tasks.Where(t => t.Status == DownloadStatus.Completed))
            _notifiedCompletedIds.Add(existing.Id);

        _manager.LogReceived += msg => Dispatcher.BeginInvoke(() => AppendLog(msg));
        _manager.TaskUpdated += task =>
        {
            if (task.Status == DownloadStatus.Completed && _notifiedCompletedIds.Add(task.Id))
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (!IsVisible || WindowState == WindowState.Minimized)
                        _trayIcon?.ShowBalloon("FastDM 下载完成", task.FileName);
                });
            }
        };

        _taskView = CollectionViewSource.GetDefaultView(_manager.Tasks);
        _taskView.Filter = FilterTask;
        TaskGrid.ItemsSource = _taskView;

        _bridgeServer = new BridgeServer(
            onDownload: HandleBrowserDownloadRequest,
            onPing: () => new
            {
                ok = true,
                app = "FastDM",
                busy = _manager.ActiveDownloadCount > 0,
                active = _manager.ActiveDownloadCount,
                queued = _manager.Tasks.Count(t => t.Status == DownloadStatus.Queued)
            });

        _trayIcon = new TrayIconService();
        _trayIcon.ShowWindowRequested += () => Dispatcher.BeginInvoke(RestoreFromTray);
        _trayIcon.AddDownloadRequested += () => Dispatcher.BeginInvoke(() =>
        {
            RestoreFromTray();
            AddTask_Click(this, new RoutedEventArgs());
        });
        _trayIcon.ResumeAllRequested += () => Dispatcher.BeginInvoke(() =>
        {
            foreach (var t in _manager.Tasks.Where(x => x.Status is DownloadStatus.Paused or DownloadStatus.Error).ToList())
                _manager.StartOrQueueTask(t);
        });
        _trayIcon.PauseAllRequested += () => Dispatcher.BeginInvoke(_manager.PauseAll);
        _trayIcon.OpenSettingsRequested += () => Dispatcher.BeginInvoke(() =>
        {
            RestoreFromTray();
            OpenSettings_Click(this, new RoutedEventArgs());
        });
        _trayIcon.CheckUpdateRequested += () => Dispatcher.BeginInvoke(() =>
        {
            RestoreFromTray();
            CheckUpdate_Click(this, new RoutedEventArgs());
        });
        _trayIcon.ExitRequested += () => Dispatcher.BeginInvoke(ExitApplication);

        RefreshSettingsBadges();
        ApplyBridgeSetting();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _uiTimer.Tick += (_, _) => RefreshLiveUi();
        _uiTimer.Start();

        Closing += MainWindow_Closing;
    }

    private void RestoreFromTray()
    {
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void ExitApplication()
    {
        _isRealExit = true;
        Close();
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isRealExit && _manager.Settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            if (!_shownTrayTipOnce)
            {
                _shownTrayTipOnce = true;
                _trayIcon.ShowBalloon("FastDM 已最小化到托盘", "正在后台运行并监听浏览器下载，右键托盘图标可退出。");
            }
            return;
        }

        _uiTimer.Stop();
        _manager.PauseAll();
        _manager.SaveTasks();
        _bridgeServer.Dispose();
        _trayIcon.Dispose();
    }

    private object HandleBrowserDownloadRequest(BrowserDownloadRequest req)
    {
        Dispatcher.BeginInvoke(() =>
        {
            AppendLog($"浏览器接管请求：{req.FileName ?? req.Url}");
            if (_manager.Settings.AutoStartBrowserDownloads)
            {
                var item = _manager.AddTask(
                    url: req.Url,
                    saveDirectory: _manager.Settings.DefaultSaveDirectory,
                    fileName: req.FileName,
                    threadCount: _manager.Settings.DefaultThreads,
                    extraHeaders: req.ExtraHeaders,
                    autoStart: true);
                TaskGrid.SelectedItem = item;
            }
            else
            {
                var dlg = new AddDownloadWindow(_manager.Settings, req.Url, req.FileName) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    var item = _manager.AddTask(
                        url: dlg.DownloadUrl,
                        saveDirectory: dlg.SaveDirectory,
                        fileName: dlg.CustomFileName,
                        threadCount: dlg.ThreadCount,
                        extraHeaders: req.ExtraHeaders,
                        autoStart: dlg.StartImmediately);
                    TaskGrid.SelectedItem = item;
                }
            }
        });

        return new
        {
            ok = true,
            accepted = true,
            active = _manager.ActiveDownloadCount
        };
    }

    private void ApplyBridgeSetting()
    {
        if (_manager.Settings.EnableBrowserBridge)
        {
            try
            {
                _bridgeServer.Start(_manager.Settings.BridgePort);
                BridgeBadgeText.Text = $"浏览器接管: 127.0.0.1:{_bridgeServer.Port}";
                BridgeBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(46, 125, 50));
                BridgeBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(232, 245, 233));
                AppendLog($"浏览器接管服务已启动：http://127.0.0.1:{_bridgeServer.Port}");
            }
            catch (Exception ex)
            {
                BridgeBadgeText.Text = "浏览器接管: 启动失败";
                BridgeBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(198, 40, 40));
                BridgeBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(255, 235, 238));
                AppendLog($"浏览器接管服务启动失败（端口 {_manager.Settings.BridgePort}）：{ex.Message}");
            }
        }
        else
        {
            _bridgeServer.Stop();
            BridgeBadgeText.Text = "浏览器接管: 已关闭";
            BridgeBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(96, 112, 128));
            BridgeBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(236, 239, 241));
        }
    }

    private void RefreshSettingsBadges()
    {
        var proxy = _manager.Settings.GetProxyAddress();
        ProxyBadgeText.Text = proxy is not null ? $"代理: {proxy}" : "代理: 未启用";
    }

    private bool FilterTask(object obj)
    {
        if (obj is not DownloadTaskItem item)
            return false;

        return _currentFilterTag switch
        {
            "All" => true,
            "Downloading" => item.Status is DownloadStatus.Downloading or DownloadStatus.Connecting or DownloadStatus.Reconnecting or DownloadStatus.Queued or DownloadStatus.Paused,
            "Completed" => item.Status == DownloadStatus.Completed,
            "Compressed" => item.Category == FileCategory.Compressed,
            "Programs" => item.Category == FileCategory.Programs,
            "Video" => item.Category == FileCategory.Video,
            "Documents" => item.Category == FileCategory.Documents,
            "Other" => item.Category == FileCategory.Other,
            _ => true
        };
    }

    private void CategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_taskView is null) return;
        if (CategoryList.SelectedItem is ListBoxItem item && item.Tag is string tag)
        {
            _currentFilterTag = tag;
            _taskView.Refresh();
        }
    }

    private void RefreshLiveUi()
    {
        double totalSpeed = 0;
        int active = 0;
        foreach (var t in _manager.Tasks)
        {
            if (t.Status is DownloadStatus.Downloading or DownloadStatus.Reconnecting)
            {
                totalSpeed += t.SpeedBytesPerSec;
                active++;
            }
        }

        TotalSpeedText.Text = $"总速度: {DownloadTaskItem.FormatBytes(totalSpeed)}/s";
        StatusSummaryText.Text = $"共 {_manager.Tasks.Count} 个任务 | 正在下载: {active} | 已完成: {_manager.Tasks.Count(t => t.Status == DownloadStatus.Completed)}";

        var trayText = active > 0
            ? $"FastDM - 下载中 ({active} 个任务, {DownloadTaskItem.FormatBytes(totalSpeed)}/s)"
            : "FastDM - 空闲就绪";
        _trayIcon.UpdateTooltip(trayText);

        UpdateSelectedTaskDetails();
    }

    private void UpdateSelectedTaskDetails()
    {
        if (TaskGrid.SelectedItem is not DownloadTaskItem task)
        {
            SelectedTaskInfoText.Text = "请选择一个下载任务查看各线程分块实时进度";
            ChunkCanvas.Children.Clear();
            ChunkGrid.ItemsSource = null;
            return;
        }

        SelectedTaskInfoText.Text =
            $"{task.FileName}  |  {DownloadTaskItem.FormatBytes(task.DownloadedBytes)} / {task.TotalSizeDisplay}  |  {task.StatusDisplay}  |  保存路径: {task.FullPath}";

        var snapshot = task.Chunks.ToList();
        ChunkGrid.ItemsSource = snapshot;
        DrawChunkBar(task.TotalSize, snapshot);
    }

    private void DrawChunkBar(long totalSize, List<ChunkState> chunks)
    {
        ChunkCanvas.Children.Clear();
        double width = ChunkCanvas.ActualWidth;
        double height = ChunkCanvas.ActualHeight;
        if (width <= 2 || height <= 2 || totalSize <= 0 || chunks.Count == 0)
            return;

        Color[] palette =
        [
            Color.FromRgb(38, 166, 154),
            Color.FromRgb(33, 150, 243),
            Color.FromRgb(63, 81, 181),
            Color.FromRgb(76, 175, 80)
        ];

        for (int i = 0; i < chunks.Count; i++)
        {
            var c = chunks[i];
            double x0 = (double)c.Start / totalSize * width;
            double doneEnd = Math.Min(c.Current, c.End + 1);
            double fillX = doneEnd / totalSize * width;

            if (fillX > x0)
            {
                var rect = new Rectangle
                {
                    Width = Math.Max(1, fillX - x0),
                    Height = height,
                    Fill = new SolidColorBrush(palette[i % palette.Length])
                };
                Canvas.SetLeft(rect, x0);
                Canvas.SetTop(rect, 0);
                ChunkCanvas.Children.Add(rect);
            }

            if (i > 0)
            {
                var line = new Line
                {
                    X1 = x0,
                    X2 = x0,
                    Y1 = 0,
                    Y2 = height,
                    Stroke = Brushes.White,
                    StrokeThickness = 1
                };
                ChunkCanvas.Children.Add(line);
            }
        }
    }

    private void ChunkCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateSelectedTaskDetails();

    private void TaskGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelectedTaskDetails();

    private List<DownloadTaskItem> GetSelectedTasks() =>
        TaskGrid.SelectedItems.OfType<DownloadTaskItem>().ToList();

    private void AddTask_Click(object sender, RoutedEventArgs e)
    {
        string? clipUrl = null;
        try
        {
            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText().Trim();
                if (Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    clipUrl = text;
                }
            }
        }
        catch
        {
            // 忽略剪贴板占用
        }

        var dlg = new AddDownloadWindow(_manager.Settings, clipUrl) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            var item = _manager.AddTask(
                url: dlg.DownloadUrl,
                saveDirectory: dlg.SaveDirectory,
                fileName: dlg.CustomFileName,
                threadCount: dlg.ThreadCount,
                autoStart: dlg.StartImmediately);
            TaskGrid.SelectedItem = item;
        }
    }

    private void ResumeSelected_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in GetSelectedTasks())
            _manager.StartOrQueueTask(item);
    }

    private void PauseSelected_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in GetSelectedTasks())
            _manager.PauseTask(item);
    }

    private void PauseAll_Click(object sender, RoutedEventArgs e) => _manager.PauseAll();

    private void RestartSelected_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in GetSelectedTasks())
            _manager.RestartTask(item);
    }

    private void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedTasks();
        if (selected.Count == 0) return;
        foreach (var item in selected)
            _manager.DeleteTask(item, deleteFiles: false);
    }

    private void DeleteWithFiles_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedTasks();
        if (selected.Count == 0) return;
        var res = MessageBox.Show(
            $"确定删除选中的 {selected.Count} 个任务及其本地文件吗？",
            "确认删除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        foreach (var item in selected)
            _manager.DeleteTask(item, deleteFiles: true);
    }

    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (TaskGrid.SelectedItem is not DownloadTaskItem item) return;
        if (!File.Exists(item.FullPath))
        {
            MessageBox.Show($"文件尚未完成或不存在：\n{item.FullPath}", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (TaskGrid.SelectedItem is not DownloadTaskItem item) return;
        if (File.Exists(item.FullPath))
        {
            Process.Start("explorer.exe", $"/select,\"{item.FullPath}\"");
        }
        else if (Directory.Exists(item.SaveDirectory))
        {
            Process.Start(new ProcessStartInfo(item.SaveDirectory) { UseShellExecute = true });
        }
    }

    private void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        if (TaskGrid.SelectedItem is DownloadTaskItem item)
            Clipboard.SetText(item.Url);
    }

    private void TaskGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TaskGrid.SelectedItem is DownloadTaskItem item && item.Status == DownloadStatus.Completed)
            OpenFile_Click(sender, e);
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsWindow(_manager.Settings) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _manager.UpdateSettings(dlg.UpdatedSettings);
            RefreshSettingsBadges();
            ApplyBridgeSetting();
        }
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        CheckUpdateButton.Content = "🔄 检查中...";
        AppendLog("正在检查 GitHub 最新发行版...");

        try
        {
            var checker = new UpdateChecker();
            var result = await checker.CheckLatestReleaseAsync(
                proxyAddress: _manager.Settings.GetProxyAddress());

            if (result.HasUpdate)
            {
                AppendLog($"发现新版本 v{result.LatestVersion}（当前 v{result.CurrentVersion}）");
                var notesPreview = string.IsNullOrWhiteSpace(result.ReleaseNotes)
                    ? "（无更新说明）"
                    : (result.ReleaseNotes.Length > 300 ? result.ReleaseNotes[..300] + "..." : result.ReleaseNotes);

                var actionHint = !string.IsNullOrWhiteSpace(result.AssetDownloadUrl)
                    ? "是否立即使用 FastDM 下载新版安装程序？"
                    : "是否在浏览器中打开发行版页面？";

                var choice = MessageBox.Show(
                    $"发现 GitHub 新发行版！\n\n" +
                    $"当前版本：v{result.CurrentVersion}\n" +
                    $"最新版本：v{result.LatestVersion}\n\n" +
                    $"更新说明：\n{notesPreview}\n\n" +
                    actionHint,
                    "发现新版本",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);

                if (choice == MessageBoxResult.Yes)
                {
                    if (!string.IsNullOrWhiteSpace(result.AssetDownloadUrl))
                    {
                        var item = _manager.AddTask(
                            url: result.AssetDownloadUrl,
                            saveDirectory: _manager.Settings.DefaultSaveDirectory,
                            fileName: result.AssetFileName,
                            threadCount: _manager.Settings.DefaultThreads,
                            autoStart: true);
                        TaskGrid.SelectedItem = item;
                    }
                    else
                    {
                        Process.Start(new ProcessStartInfo(result.ReleaseUrl) { UseShellExecute = true });
                    }
                }
            }
            else
            {
                AppendLog($"当前已是最新版本 v{result.CurrentVersion}。");
                MessageBox.Show(
                    $"当前已是最新版本（v{result.CurrentVersion}）。",
                    "检查更新",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"检查更新失败：{ex.Message}");
            MessageBox.Show(
                $"检查 GitHub 更新失败：\n{ex.Message}\n\n提示：如网络受限，可在“设置”中配置代理端口后重试。",
                "检查更新失败",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            CheckUpdateButton.Content = "🔄 检查更新";
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private void AppendLog(string message)
    {
        LogTextBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        LogTextBox.ScrollToEnd();
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e) => LogTextBox.Clear();
}
