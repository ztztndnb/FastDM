using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;
using FastDM.Core;
using FastDM.Models;

namespace FastDM.Views;

public partial class MainWindow : Window
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    private static readonly HashSet<string> ClipboardDownloadExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz", ".zst",
        ".exe", ".msi", ".msix", ".dmg", ".pkg", ".deb", ".rpm", ".apk", ".iso",
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v",
        ".mp3", ".flac", ".wav", ".aac",
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".epub", ".bin"
    };

    private readonly DownloadManager _manager;
    private readonly BridgeServer _bridgeServer;
    private readonly ICollectionView _taskView;
    private readonly DispatcherTimer _uiTimer;
    private readonly TrayIconService _trayIcon;
    private readonly HashSet<string> _notifiedCompletedIds = new();
    private readonly Queue<double> _speedHistory = new();
    private readonly Queue<string> _logLines = new();
    private const int MaxSpeedSamples = 60;
    private const int MaxLogLines = 800;
    private int _speedTickCounter;
    private HwndSource? _hwndSource;
    private bool _clipboardListenerActive;
    private string? _lastClipboardUrl;
    private bool _clipboardDialogOpen;
    private string _currentFilterTag = "All";
    private string _searchKeyword = string.Empty;
    private bool _isRealExit;
    private bool _isExitingInProgress;
    private bool _shownTrayTipOnce;

    public MainWindow(bool startMinimized = false)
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
            },
            tokenProvider: () => _manager.Settings.BridgeToken);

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

        SourceInitialized += MainWindow_SourceInitialized;
        Closing += MainWindow_Closing;

        if (startMinimized)
        {
            // 确保句柄创建以启用剪贴板监听，同时窗口静默驻留托盘
            ShowInTaskbar = false;
            WindowState = WindowState.Minimized;
            Loaded += (_, _) =>
            {
                Hide();
                ShowInTaskbar = true;
                WindowState = WindowState.Normal;
            };
        }
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(handle);
        if (_hwndSource is not null)
        {
            _hwndSource.AddHook(WndProc);
            if (AddClipboardFormatListener(handle))
                _clipboardListenerActive = true;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE && _manager.Settings.MonitorClipboard && !_clipboardDialogOpen)
        {
            Dispatcher.BeginInvoke(HandleClipboardUpdate);
        }
        return IntPtr.Zero;
    }

    private void HandleClipboardUpdate()
    {
        if (!_manager.Settings.MonitorClipboard || _clipboardDialogOpen)
            return;

        string text;
        try
        {
            if (!Clipboard.ContainsText())
                return;
            text = Clipboard.GetText().Trim();
        }
        catch
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(text) || text.Contains('\n') || text.Contains('\r') || text.Contains(' '))
            return;
        if (string.Equals(text, _lastClipboardUrl, StringComparison.OrdinalIgnoreCase))
            return;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return;

        var ext = System.IO.Path.GetExtension(Uri.UnescapeDataString(uri.AbsolutePath));
        if (string.IsNullOrEmpty(ext) || !ClipboardDownloadExtensions.Contains(ext))
            return;

        _lastClipboardUrl = text;
        _clipboardDialogOpen = true;
        try
        {
            RestoreFromTray();
            AppendLog($"剪贴板检测到可下载链接：{text}");
            var dlg = new AddDownloadWindow(_manager.Settings, text) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                TryAddTaskWithDuplicateCheck(
                    url: dlg.DownloadUrl,
                    saveDirectory: dlg.SaveDirectory,
                    fileName: dlg.CustomFileName,
                    threadCount: dlg.ThreadCount,
                    extraHeaders: null,
                    autoStart: dlg.StartImmediately,
                    isCustomDir: !string.Equals(dlg.SaveDirectory.TrimEnd('\\', '/'), _manager.Settings.DefaultSaveDirectory.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
            }
        }
        finally
        {
            _clipboardDialogOpen = false;
        }
    }

    public void RestoreFromTray()
    {
        ShowInTaskbar = true;
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private async void ExitApplication()
    {
        if (_isExitingInProgress)
            return;
        _isExitingInProgress = true;
        _isRealExit = true;
        try
        {
            await _manager.PauseAllAsync();
        }
        catch { }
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

        if (!_isExitingInProgress)
        {
            // 用户关闭了“最小化到托盘”且直接点击窗口关闭按钮：异步等待断点完整落盘后再真正关闭
            e.Cancel = true;
            ExitApplication();
            return;
        }

        if (_clipboardListenerActive && _hwndSource is not null)
        {
            RemoveClipboardFormatListener(_hwndSource.Handle);
            _hwndSource.RemoveHook(WndProc);
            _clipboardListenerActive = false;
        }

        _uiTimer.Stop();
        _manager.SaveTasks();
        _bridgeServer.Dispose();
        _trayIcon.Dispose();
    }

    private DownloadTaskItem? TryAddTaskWithDuplicateCheck(
        string url,
        string? saveDirectory,
        string? fileName,
        int? threadCount,
        Dictionary<string, string>? extraHeaders,
        bool autoStart,
        bool isCustomDir,
        bool fromBrowserAutoStart = false)
    {
        var existing = _manager.FindDuplicateTask(url);
        if (existing is not null)
        {
            if (existing.Status is DownloadStatus.Downloading or DownloadStatus.Connecting or DownloadStatus.Reconnecting or DownloadStatus.Queued)
            {
                TaskGrid.SelectedItem = existing;
                AppendLog($"重复链接提醒：{existing.FileName} 已在下载队列中，已跳过重复添加。");
                if (!fromBrowserAutoStart)
                    MessageBox.Show($"该链接已在下载队列中：\n{existing.FileName}（{existing.StatusDisplay}）", "重复链接提醒", MessageBoxButton.OK, MessageBoxImage.Information);
                return existing;
            }

            if (existing.Status == DownloadStatus.Completed && File.Exists(existing.FullPath))
            {
                var choice = MessageBox.Show(
                    $"该链接之前已下载完成：\n{existing.FileName}\n路径：{existing.FullPath}\n\n[是] 直接打开已有文件\n[否] 重新下载一份\n[取消] 忽略本次操作",
                    "重复链接提醒",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);
                if (choice == MessageBoxResult.Yes)
                {
                    Process.Start(new ProcessStartInfo(existing.FullPath) { UseShellExecute = true });
                    return existing;
                }
                if (choice == MessageBoxResult.Cancel)
                    return null;
            }
            else if (existing.Status is DownloadStatus.Paused or DownloadStatus.Error)
            {
                var choice = MessageBox.Show(
                    $"该链接已存在未完成记录：\n{existing.FileName}（{existing.StatusDisplay}，进度 {existing.ProgressDisplay}）\n\n[是] 从断点继续原任务\n[否] 新建一个独立任务\n[取消] 忽略本次操作",
                    "重复链接提醒",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);
                if (choice == MessageBoxResult.Yes)
                {
                    _manager.StartOrQueueTask(existing);
                    TaskGrid.SelectedItem = existing;
                    return existing;
                }
                if (choice == MessageBoxResult.Cancel)
                    return null;
            }
        }

        var item = _manager.AddTask(
            url: url,
            saveDirectory: saveDirectory,
            fileName: fileName,
            threadCount: threadCount,
            extraHeaders: extraHeaders,
            autoStart: autoStart,
            organizeByCategory: !isCustomDir && _manager.Settings.OrganizeByCategory);
        TaskGrid.SelectedItem = item;
        return item;
    }

    private object HandleBrowserDownloadRequest(BrowserDownloadRequest req)
    {
        Dispatcher.BeginInvoke(() =>
        {
            AppendLog($"浏览器接管请求：{req.FileName ?? req.Url}");
            if (_manager.Settings.AutoStartBrowserDownloads)
            {
                TryAddTaskWithDuplicateCheck(
                    url: req.Url,
                    saveDirectory: _manager.Settings.DefaultSaveDirectory,
                    fileName: req.FileName,
                    threadCount: _manager.Settings.DefaultThreads,
                    extraHeaders: req.ExtraHeaders,
                    autoStart: true,
                    isCustomDir: false,
                    fromBrowserAutoStart: true);
            }
            else
            {
                RestoreFromTray();
                var dlg = new AddDownloadWindow(_manager.Settings, req.Url, req.FileName) { Owner = this };
                if (dlg.ShowDialog() == true)
                {
                    TryAddTaskWithDuplicateCheck(
                        url: dlg.DownloadUrl,
                        saveDirectory: dlg.SaveDirectory,
                        fileName: dlg.CustomFileName,
                        threadCount: dlg.ThreadCount,
                        extraHeaders: req.ExtraHeaders,
                        autoStart: dlg.StartImmediately,
                        isCustomDir: !string.Equals(dlg.SaveDirectory.TrimEnd('\\', '/'), _manager.Settings.DefaultSaveDirectory.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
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

        bool categoryMatch = _currentFilterTag switch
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

        if (!categoryMatch)
            return false;

        if (!string.IsNullOrWhiteSpace(_searchKeyword))
        {
            return item.FileName.Contains(_searchKeyword, StringComparison.OrdinalIgnoreCase) ||
                   item.Url.Contains(_searchKeyword, StringComparison.OrdinalIgnoreCase) ||
                   item.StatusDisplay.Contains(_searchKeyword, StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchKeyword = SearchBox.Text.Trim();
        _taskView?.Refresh();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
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
        int pausedCount = 0;
        long activeTotalBytes = 0;
        long activeDoneBytes = 0;

        foreach (var t in _manager.Tasks)
        {
            if (t.Status is DownloadStatus.Downloading or DownloadStatus.Reconnecting or DownloadStatus.Connecting)
            {
                totalSpeed += t.SpeedBytesPerSec;
                active++;
                if (t.TotalSize > 0)
                {
                    activeTotalBytes += t.TotalSize;
                    activeDoneBytes += Math.Min(t.DownloadedBytes, t.TotalSize);
                }
            }
            else if (t.Status == DownloadStatus.Paused)
            {
                pausedCount++;
            }
        }

        var limitText = _manager.Settings.MaxGlobalSpeedKBps > 0
            ? $"（限速 {_manager.Settings.MaxGlobalSpeedKBps} KB/s）"
            : string.Empty;
        TotalSpeedText.Text = $"总速度: {DownloadTaskItem.FormatBytes(totalSpeed)}/s{limitText}";
        StatusSummaryText.Text = $"共 {_manager.Tasks.Count} 个任务 | 正在下载: {active} | 已完成: {_manager.Tasks.Count(t => t.Status == DownloadStatus.Completed)}";

        // 更新 Windows 任务栏总进度条
        if (active > 0)
        {
            if (activeTotalBytes > 0)
            {
                TaskbarProgress.ProgressState = TaskbarItemProgressState.Normal;
                TaskbarProgress.ProgressValue = Math.Clamp((double)activeDoneBytes / activeTotalBytes, 0.0, 1.0);
            }
            else
            {
                TaskbarProgress.ProgressState = TaskbarItemProgressState.Indeterminate;
            }
        }
        else if (pausedCount > 0)
        {
            TaskbarProgress.ProgressState = TaskbarItemProgressState.Paused;
            TaskbarProgress.ProgressValue = 1.0;
        }
        else
        {
            TaskbarProgress.ProgressState = TaskbarItemProgressState.None;
            TaskbarProgress.ProgressValue = 0;
        }

        var trayText = active > 0
            ? $"FastDM - 下载中 ({active} 个任务, {DownloadTaskItem.FormatBytes(totalSpeed)}/s)"
            : "FastDM - 空闲就绪";
        _trayIcon.UpdateTooltip(trayText);

        // 每 1 秒采样一次实时总速度（250ms * 4 = 1s）
        if (++_speedTickCounter >= 4)
        {
            _speedTickCounter = 0;
            _speedHistory.Enqueue(totalSpeed);
            while (_speedHistory.Count > MaxSpeedSamples)
                _speedHistory.Dequeue();
            DrawSpeedChart(totalSpeed);
        }

        UpdateSelectedTaskDetails();
    }

    private void SpeedChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double latest = _speedHistory.Count > 0 ? _speedHistory.Last() : 0;
        DrawSpeedChart(latest);
    }

    private void DrawSpeedChart(double currentSpeed)
    {
        var canvas = SpeedChartCanvas;
        canvas.Children.Clear();
        double width = canvas.ActualWidth;
        double height = canvas.ActualHeight;
        if (width <= 10 || height <= 10)
            return;

        var samples = _speedHistory.ToArray();
        double peak = samples.Length > 0 ? samples.Max() : 0;
        double maxScale = Math.Max(peak * 1.15, 1024); // 至少 1 KB/s 刻度

        SpeedChartInfoText.Text = $"最近 60 秒总下载速度趋势（峰值: {DownloadTaskItem.FormatBytes(peak)}/s）";
        SpeedChartCurrentText.Text = $"当前: {DownloadTaskItem.FormatBytes(currentSpeed)}/s";

        // 水平参考网格线
        for (int i = 1; i <= 3; i++)
        {
            double y = height * i / 4.0;
            var gridLine = new Line
            {
                X1 = 0,
                X2 = width,
                Y1 = y,
                Y2 = y,
                Stroke = new SolidColorBrush(Color.FromRgb(230, 236, 242)),
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 4, 4 }
            };
            canvas.Children.Add(gridLine);
        }

        // Y 轴刻度标签
        var maxLabel = new TextBlock
        {
            Text = $"{DownloadTaskItem.FormatBytes(maxScale)}/s",
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.FromRgb(120, 136, 152))
        };
        Canvas.SetLeft(maxLabel, 4);
        Canvas.SetTop(maxLabel, 2);
        canvas.Children.Add(maxLabel);

        if (samples.Length < 2)
            return;

        var linePoints = new PointCollection();
        var areaPoints = new PointCollection();
        double stepX = width / (MaxSpeedSamples - 1);
        double startX = width - (samples.Length - 1) * stepX;

        areaPoints.Add(new Point(startX, height));
        for (int i = 0; i < samples.Length; i++)
        {
            double x = startX + i * stepX;
            double ratio = Math.Clamp(samples[i] / maxScale, 0.0, 1.0);
            double y = height - ratio * (height - 14) - 2;
            var pt = new Point(x, y);
            linePoints.Add(pt);
            areaPoints.Add(pt);
        }
        areaPoints.Add(new Point(width, height));

        var area = new Polygon
        {
            Points = areaPoints,
            Fill = new LinearGradientBrush(
                Color.FromArgb(95, 25, 118, 210),
                Color.FromArgb(10, 25, 118, 210),
                90)
        };
        canvas.Children.Add(area);

        var polyline = new Polyline
        {
            Points = linePoints,
            Stroke = new SolidColorBrush(Color.FromRgb(25, 118, 210)),
            StrokeThickness = 2
        };
        canvas.Children.Add(polyline);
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

        var snapshot = task.SnapshotChunks();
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
            TryAddTaskWithDuplicateCheck(
                url: dlg.DownloadUrl,
                saveDirectory: dlg.SaveDirectory,
                fileName: dlg.CustomFileName,
                threadCount: dlg.ThreadCount,
                extraHeaders: null,
                autoStart: dlg.StartImmediately,
                isCustomDir: !string.Equals(dlg.SaveDirectory.TrimEnd('\\', '/'), _manager.Settings.DefaultSaveDirectory.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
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

    private async void RestartSelected_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in GetSelectedTasks())
            await _manager.RestartTaskAsync(item);
    }

    private async void RefreshUrl_Click(object sender, RoutedEventArgs e)
    {
        if (TaskGrid.SelectedItem is not DownloadTaskItem item) return;
        if (item.Status == DownloadStatus.Completed)
        {
            MessageBox.Show("该任务已下载完成，无需刷新下载地址。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string? clipUrl = null;
        try
        {
            if (Clipboard.ContainsText())
            {
                var txt = Clipboard.GetText().Trim();
                if (Uri.TryCreate(txt, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    clipUrl = txt;
                }
            }
        }
        catch { }

        var dlg = new RefreshUrlWindow(item, clipUrl) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            await _manager.RefreshTaskAddressAsync(
                item,
                dlg.NewUrl,
                dlg.NewCookie,
                dlg.NewReferer,
                dlg.ResumeImmediately);
        }
    }

    private async void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedTasks();
        if (selected.Count == 0) return;
        foreach (var item in selected)
            await _manager.DeleteTaskAsync(item, deleteFiles: false);
    }

    private async void DeleteWithFiles_Click(object sender, RoutedEventArgs e)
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
            await _manager.DeleteTaskAsync(item, deleteFiles: true);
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

    private void VerifyHash_Click(object sender, RoutedEventArgs e)
    {
        if (TaskGrid.SelectedItem is not DownloadTaskItem item) return;
        if (!File.Exists(item.FullPath))
        {
            MessageBox.Show($"文件尚未完成或不存在：\n{item.FullPath}", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new HashVerifyWindow(item.FullPath) { Owner = this };
        dlg.ShowDialog();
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
        var entry = $"[{DateTime.Now:HH:mm:ss}] {message}";
        _logLines.Enqueue(entry);
        if (_logLines.Count > MaxLogLines)
        {
            while (_logLines.Count > MaxLogLines)
                _logLines.Dequeue();
            LogTextBox.Text = string.Join(Environment.NewLine, _logLines) + Environment.NewLine;
        }
        else
        {
            LogTextBox.AppendText(entry + Environment.NewLine);
        }
        LogTextBox.ScrollToEnd();
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e)
    {
        _logLines.Clear();
        LogTextBox.Clear();
    }
}
