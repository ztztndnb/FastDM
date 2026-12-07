using System.Collections.ObjectModel;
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

    private static readonly SolidColorBrush[] ChunkPaletteBrushes =
    [
        CreateFrozenBrush(38, 166, 154),
        CreateFrozenBrush(59, 130, 246),
        CreateFrozenBrush(99, 102, 241),
        CreateFrozenBrush(34, 197, 94)
    ];

    private static readonly SolidColorBrush DarkDividerBrush = CreateFrozenBrush(26, 32, 46);
    private static readonly SolidColorBrush LightAccentBrush = CreateFrozenBrush(25, 118, 210);
    private static readonly SolidColorBrush DarkAccentBrush = CreateFrozenBrush(59, 130, 246);
    private static readonly LinearGradientBrush LightAreaBrush = CreateFrozenAreaBrush(25, 118, 210);
    private static readonly LinearGradientBrush DarkAreaBrush = CreateFrozenAreaBrush(59, 130, 246);
    private static readonly DoubleCollection GridDashArray = CreateFrozenDashArray();

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush CreateFrozenAreaBrush(byte r, byte g, byte b)
    {
        var brush = new LinearGradientBrush(
            Color.FromArgb(100, r, g, b),
            Color.FromArgb(8, r, g, b),
            90);
        brush.Freeze();
        return brush;
    }

    private static DoubleCollection CreateFrozenDashArray()
    {
        var dc = new DoubleCollection { 4, 4 };
        dc.Freeze();
        return dc;
    }

    private readonly DownloadManager _manager;
    private readonly BridgeServer _bridgeServer;
    private readonly ICollectionView _taskView;
    private readonly ObservableCollection<ChunkDisplayRow> _chunkRows = new();
    private readonly ObservableCollection<string> _logEntries = new();
    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly TrayIconService _trayIcon;
    private readonly HashSet<string> _notifiedCompletedIds = new();
    private readonly Queue<double> _speedHistory = new();
    private const int MaxSpeedSamples = 60;
    private const int MaxLogLines = 800;
    private int _speedTickCounter;
    private bool _hasNonZeroSpeedHistory;
    private volatile bool _uiStateDirty = true;
    private HwndSource? _hwndSource;
    private bool _clipboardListenerActive;
    private string? _lastClipboardUrl;
    private bool _clipboardDialogOpen;
    private string _currentFilterTag = "All";
    private string _searchKeyword = string.Empty;
    private bool _isRealExit;
    private bool _isExitingInProgress;
    private bool _shownTrayTipOnce;
    private bool _isDetailCollapsed;
    private GridLength _lastExpandedDetailHeight = new(215);

    public MainWindow(bool startMinimized = false)
    {
        InitializeComponent();
        Title = $"FastDM v{UpdateChecker.CurrentVersion} - 高性能多线程下载器";

        _manager = new DownloadManager();
        BindingOperations.EnableCollectionSynchronization(_manager.Tasks, _manager.TasksSyncRoot);
        ThemeManager.ApplyTheme(_manager.Settings.DarkMode);
        UpdateThemeIcon();

        foreach (var existing in _manager.Tasks.Where(t => t.Status == DownloadStatus.Completed))
            _notifiedCompletedIds.Add(existing.Id);

        _manager.LogReceived += msg => Dispatcher.BeginInvoke(() => AppendLog(msg));
        _manager.TaskUpdated += task =>
        {
            _uiStateDirty = true;
            if (task.Status == DownloadStatus.Completed && _notifiedCompletedIds.Add(task.Id))
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (!IsVisible || WindowState == WindowState.Minimized)
                        _trayIcon?.ShowBalloon("FastDM 下载完成", task.FileName);
                    else
                        ShowToast($"下载完成：{task.FileName}");
                });
            }
        };

        _taskView = CollectionViewSource.GetDefaultView(_manager.Tasks);
        _taskView.Filter = FilterTask;
        TaskGrid.ItemsSource = _taskView;
        ChunkGrid.ItemsSource = _chunkRows;
        LogListBox.ItemsSource = _logEntries;

        _bridgeServer = new BridgeServer(
            onDownload: HandleBrowserDownloadRequest,
            onPing: () => new
            {
                ok = true,
                app = "FastDM",
                busy = _manager.ActiveDownloadCount > 0,
                active = _manager.ActiveDownloadCount,
                queued = _manager.QueuedCount,
                config = new
                {
                    blockedSites = _manager.Settings.GetBlockedSiteList(),
                    bypassKey = _manager.Settings.GetNormalizedBypassKey()
                }
            },
            tokenProvider: () => _manager.Settings.BridgeToken,
            configProvider: () => new
            {
                blockedSites = _manager.Settings.GetBlockedSiteList(),
                bypassKey = _manager.Settings.GetNormalizedBypassKey()
            },
            isSiteBlocked: url => _manager.Settings.IsSiteBlocked(url));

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

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2600) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBorder.Visibility = Visibility.Collapsed;
        };

        RefreshSettingsBadges();
        ApplyBridgeSetting();
        RefreshCountsAndEmptyState();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _uiTimer.Tick += (_, _) => RefreshLiveUi();
        _uiTimer.Start();

        SourceInitialized += MainWindow_SourceInitialized;
        Closing += MainWindow_Closing;
        StateChanged += (_, _) =>
        {
            if (IsVisible && WindowState != WindowState.Minimized)
            {
                _uiStateDirty = true;
                RefreshLiveUi();
            }
        };

        if (startMinimized)
        {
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
        ThemeManager.ApplyWindowTitleBarTheme(this);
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

    private void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastBorder.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void ToggleTheme_Click(object sender, RoutedEventArgs e)
    {
        _manager.Settings.DarkMode = !_manager.Settings.DarkMode;
        _manager.Settings.Save();
        ThemeManager.ApplyTheme(_manager.Settings.DarkMode);
        UpdateThemeIcon();
        DrawSpeedChart(_speedHistory.Count > 0 ? _speedHistory.Last() : 0);
        ShowToast(_manager.Settings.DarkMode ? "已切换至深色模式" : "已切换至浅色模式");
    }

    private void UpdateThemeIcon()
    {
        // 深色模式下显示太阳图标，浅色模式下显示月亮图标
        ThemeIconPath.Data = Geometry.Parse(
            _manager.Settings.DarkMode
                ? "M12,7 A5,5 0 1,0 12,17 A5,5 0 1,0 12,7 Z M11,1 H13 V4 H11 Z M11,20 H13 V23 H11 Z M4.22,5.64 L5.64,4.22 L7.76,6.34 L6.34,7.76 Z M16.24,17.66 L17.66,16.24 L19.78,18.36 L18.36,19.78 Z M1,11 H4 V13 H1 Z M20,11 H23 V13 H20 Z M6.34,16.24 L7.76,17.66 L5.64,19.78 L4.22,18.36 Z M18.36,4.22 L19.78,5.64 L17.66,7.76 L16.24,6.34 Z"
                : "M12,3 A9,9 0 1,0 21,12 C21,11.54 20.96,11.09 20.89,10.65 A7,7 0 0,1 13.35,3.11 C12.91,3.04 12.46,3 12,3 Z");
    }

    private void ToggleProxyQuick_Click(object sender, RoutedEventArgs e)
    {
        _manager.Settings.UseProxy = !_manager.Settings.UseProxy;
        _manager.UpdateSettings(_manager.Settings);
        RefreshSettingsBadges();
        var proxy = _manager.Settings.GetProxyAddress();
        ShowToast(proxy is not null ? $"代理已启用：{proxy}" : "代理已关闭（切换为直连）");
    }

    private void ToggleDetailPanel_Click(object sender, RoutedEventArgs e)
    {
        if (!_isDetailCollapsed)
        {
            _lastExpandedDetailHeight = DetailPanelRow.Height;
            DetailPanelRow.Height = new GridLength(36);
            _isDetailCollapsed = true;
            DetailChevronPath.Data = Geometry.Parse("M7.41,15.41 L12,10.83 L16.59,15.41 L18,14 L12,8 L6,14 Z");
        }
        else
        {
            DetailPanelRow.Height = _lastExpandedDetailHeight.Value < 120 ? new GridLength(215) : _lastExpandedDetailHeight;
            _isDetailCollapsed = false;
            DetailChevronPath.Data = Geometry.Parse("M7.41,8.59 L12,13.17 L16.59,8.59 L18,10 L12,16 L6,10 Z");
            _uiStateDirty = true;
            RefreshLiveUi();
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.UnicodeText) || e.Data.GetDataPresent(DataFormats.Text))
            e.Effects = DragDropEffects.Copy;
        else
            e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        try
        {
            var raw = (e.Data.GetData(DataFormats.UnicodeText) ?? e.Data.GetData(DataFormats.Text)) as string;
            var url = raw?.Trim();
            if (!string.IsNullOrWhiteSpace(url) &&
                Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                OpenAddDownloadDialog(url);
            }
            else
            {
                ShowToast("拖入的内容不是有效的 HTTP/HTTPS 下载链接");
            }
        }
        catch { }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool inTextInput = Keyboard.FocusedElement is TextBox or PasswordBox;
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Key == Key.N)
            {
                AddTask_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (e.Key == Key.F)
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == Key.OemComma)
            {
                OpenSettings_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
        }
        else if (!inTextInput && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (e.Key == Key.Space && TaskGrid.SelectedItem is DownloadTaskItem selected)
            {
                if (selected.IsActive)
                    _manager.PauseTask(selected);
                else if (selected.CanTogglePauseResume)
                    _manager.StartOrQueueTask(selected);
                e.Handled = true;
            }
            else if (e.Key == Key.Delete && TaskGrid.SelectedItems.Count > 0)
            {
                DeleteSelected_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
        }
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

        if (string.IsNullOrWhiteSpace(text))
            return;
        if (string.Equals(text, _lastClipboardUrl, StringComparison.OrdinalIgnoreCase))
            return;
        if (!DownloadEngine.IsLikelyDownloadUrl(text))
            return;
        if (_manager.Settings.IsSiteBlocked(text))
            return;

        _lastClipboardUrl = text;
        _clipboardDialogOpen = true;
        try
        {
            RestoreFromTray();
            AppendLog($"剪贴板检测到可下载链接：{text}");
            OpenAddDownloadDialog(text);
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
        _uiStateDirty = true;
        RefreshLiveUi();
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
        _toastTimer.Stop();
        _manager.Dispose();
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
                ShowToast($"「{existing.FileName}」已在下载队列中");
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
        _uiStateDirty = true;
        RefreshCountsAndEmptyState();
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
                ShowToast($"已接管浏览器下载：{req.FileName ?? DownloadEngine.ExtractFileName(req.Url)}");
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
                BridgeBadgeText.Text = $"接管:{_bridgeServer.Port}";
                BridgePillButton.SetResourceReference(BackgroundProperty, "SuccessSoftBrush");
                BridgePillButton.SetResourceReference(ForegroundProperty, "SuccessBrush");
                BridgeDot.SetResourceReference(Shape.FillProperty, "SuccessBrush");
                AppendLog($"浏览器接管服务已启动：http://127.0.0.1:{_bridgeServer.Port}");
            }
            catch (Exception ex)
            {
                BridgeBadgeText.Text = "接管失败";
                BridgePillButton.SetResourceReference(BackgroundProperty, "DangerSoftBrush");
                BridgePillButton.SetResourceReference(ForegroundProperty, "DangerBrush");
                BridgeDot.SetResourceReference(Shape.FillProperty, "DangerBrush");
                AppendLog($"浏览器接管服务启动失败（端口 {_manager.Settings.BridgePort}）：{ex.Message}");
            }
        }
        else
        {
            _bridgeServer.Stop();
            BridgeBadgeText.Text = "接管已关闭";
            BridgePillButton.SetResourceReference(BackgroundProperty, "NeutralSoftBrush");
            BridgePillButton.SetResourceReference(ForegroundProperty, "TextSecondaryBrush");
            BridgeDot.SetResourceReference(Shape.FillProperty, "TextSecondaryBrush");
        }
    }

    private void RefreshSettingsBadges()
    {
        var proxy = _manager.Settings.GetProxyAddress();
        if (proxy is not null)
        {
            ProxyBadgeText.Text = $"代理: {proxy}";
            ProxyPillButton.SetResourceReference(BackgroundProperty, "PrimarySoftBrush");
            ProxyPillButton.SetResourceReference(ForegroundProperty, "PrimaryBrush");
        }
        else
        {
            ProxyBadgeText.Text = "代理: 关闭";
            ProxyPillButton.SetResourceReference(BackgroundProperty, "NeutralSoftBrush");
            ProxyPillButton.SetResourceReference(ForegroundProperty, "TextSecondaryBrush");
        }

        if (_manager.Settings.MaxGlobalSpeedKBps > 0)
        {
            SpeedLimitPillText.Text = $"限速: {_manager.Settings.MaxGlobalSpeedKBps} KB/s";
            SpeedLimitPillButton.SetResourceReference(BackgroundProperty, "WarningSoftBrush");
            SpeedLimitPillButton.SetResourceReference(ForegroundProperty, "WarningBrush");
        }
        else
        {
            SpeedLimitPillText.Text = "不限速";
            SpeedLimitPillButton.SetResourceReference(BackgroundProperty, "NeutralSoftBrush");
            SpeedLimitPillButton.SetResourceReference(ForegroundProperty, "TextSecondaryBrush");
        }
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

    private static void SetTextIfChanged(TextBlock block, string value)
    {
        if (!string.Equals(block.Text, value, StringComparison.Ordinal))
            block.Text = value;
    }

    private void RefreshCountsAndEmptyState()
    {
        int total = 0, downloading = 0, completed = 0;
        int compressed = 0, programs = 0, video = 0, documents = 0, other = 0;

        foreach (var t in _manager.Tasks)
        {
            total++;
            if (t.Status == DownloadStatus.Completed)
                completed++;
            else if (t.Status is DownloadStatus.Downloading or DownloadStatus.Connecting or DownloadStatus.Reconnecting or DownloadStatus.Queued or DownloadStatus.Paused)
                downloading++;

            switch (t.Category)
            {
                case FileCategory.Compressed: compressed++; break;
                case FileCategory.Programs: programs++; break;
                case FileCategory.Video: video++; break;
                case FileCategory.Documents: documents++; break;
                default: other++; break;
            }
        }

        SetTextIfChanged(CountAllText, total.ToString());
        SetTextIfChanged(CountDownloadingText, downloading.ToString());
        SetTextIfChanged(CountCompletedText, completed.ToString());
        SetTextIfChanged(CountCompressedText, compressed.ToString());
        SetTextIfChanged(CountProgramsText, programs.ToString());
        SetTextIfChanged(CountVideoText, video.ToString());
        SetTextIfChanged(CountDocumentsText, documents.ToString());
        SetTextIfChanged(CountOtherText, other.ToString());

        bool isEmpty = _taskView.IsEmpty;
        EmptyStatePanel.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        SetTextIfChanged(
            EmptyStateTitle,
            string.IsNullOrWhiteSpace(_searchKeyword)
                ? "暂无下载任务"
                : $"未找到匹配「{_searchKeyword}」的任务");
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchKeyword = SearchBox.Text.Trim();
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchBtn.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Collapsed : Visibility.Visible;
        _taskView?.Refresh();
        RefreshCountsAndEmptyState();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e) => SearchBox.Clear();

    private void CategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_taskView is null) return;
        if (CategoryList.SelectedItem is ListBoxItem item && item.Tag is string tag)
        {
            _currentFilterTag = tag;
            _taskView.Refresh();
            RefreshCountsAndEmptyState();
        }
    }

    private void RefreshLiveUi()
    {
        double totalSpeed = 0;
        int active = 0;
        int pausedCount = 0;
        int completedCount = 0;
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
            else if (t.Status == DownloadStatus.Completed)
            {
                completedCount++;
            }
        }

        bool isUiVisible = IsVisible && WindowState != WindowState.Minimized;
        bool wasDirty = _uiStateDirty;
        _uiStateDirty = false;

        var speedStr = $"{DownloadTaskItem.FormatBytes(totalSpeed)}/s";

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
            ? $"FastDM - 下载中 ({active} 个任务, {speedStr})"
            : "FastDM - 空闲就绪";
        _trayIcon.UpdateTooltip(trayText);

        bool sampleTick = ++_speedTickCounter >= 4;
        if (sampleTick)
        {
            _speedTickCounter = 0;
            if (active > 0 || totalSpeed > 0 || _hasNonZeroSpeedHistory || _speedHistory.Count < 2)
            {
                _speedHistory.Enqueue(totalSpeed);
                while (_speedHistory.Count > MaxSpeedSamples)
                    _speedHistory.Dequeue();
                _hasNonZeroSpeedHistory = _speedHistory.Any(v => v > 0);
            }
        }

        // 窗口隐藏到托盘或最小化时跳过重绘，显著降低后台空闲 CPU 占用
        if (!isUiVisible)
            return;

        // 空闲且无状态变更时跳过高频控件重绘，仅在速度曲线仍在衰减或状态脏时更新
        bool shouldRefreshControls = active > 0 || wasDirty;
        if (shouldRefreshControls)
        {
            var limitText = _manager.Settings.MaxGlobalSpeedKBps > 0
                ? $"（限速 {_manager.Settings.MaxGlobalSpeedKBps} KB/s）"
                : string.Empty;
            SetTextIfChanged(TotalSpeedText, $"总速度: {speedStr}{limitText}");
            SetTextIfChanged(StatusSummaryText, $"共 {_manager.Tasks.Count} 个任务 | 正在下载: {active} | 已完成: {completedCount}");
            RefreshCountsAndEmptyState();
        }

        if (!_isDetailCollapsed)
        {
            int tabIndex = DetailTabControl.SelectedIndex;
            if (tabIndex == 0 && shouldRefreshControls)
                UpdateSelectedTaskDetails();
            else if (tabIndex == 1 && (sampleTick || wasDirty) && (active > 0 || _hasNonZeroSpeedHistory || wasDirty))
                DrawSpeedChart(totalSpeed);
        }
    }

    private void DetailTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _isDetailCollapsed || !ReferenceEquals(e.Source, DetailTabControl))
            return;
        if (DetailTabControl.SelectedIndex == 0)
            UpdateSelectedTaskDetails();
        else if (DetailTabControl.SelectedIndex == 1)
            DrawSpeedChart(_speedHistory.Count > 0 ? _speedHistory.Last() : 0);
        else if (DetailTabControl.SelectedIndex == 2 && _logEntries.Count > 0)
            LogListBox.ScrollIntoView(_logEntries[^1]);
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
        double maxScale = Math.Max(peak * 1.15, 1024);

        SpeedChartInfoText.Text = $"最近 60 秒总下载速度趋势（峰值: {DownloadTaskItem.FormatBytes(peak)}/s）";
        SpeedChartCurrentText.Text = $"当前: {DownloadTaskItem.FormatBytes(currentSpeed)}/s";

        var gridBrush = TryFindResource("ChartGridBrush") as Brush ?? Brushes.LightGray;
        var labelBrush = TryFindResource("TextSecondaryBrush") as Brush ?? Brushes.Gray;
        var accentBrush = ThemeManager.IsDarkMode ? DarkAccentBrush : LightAccentBrush;
        var areaBrush = ThemeManager.IsDarkMode ? DarkAreaBrush : LightAreaBrush;

        for (int i = 1; i <= 3; i++)
        {
            double y = height * i / 4.0;
            var gridLine = new Line
            {
                X1 = 0,
                X2 = width,
                Y1 = y,
                Y2 = y,
                Stroke = gridBrush,
                StrokeThickness = 1,
                StrokeDashArray = GridDashArray
            };
            canvas.Children.Add(gridLine);
        }

        var maxLabel = new TextBlock
        {
            Text = $"{DownloadTaskItem.FormatBytes(maxScale)}/s",
            FontSize = 10,
            Foreground = labelBrush
        };
        Canvas.SetLeft(maxLabel, 6);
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
            double y = height - ratio * (height - 16) - 2;
            var pt = new Point(x, y);
            linePoints.Add(pt);
            areaPoints.Add(pt);
        }
        areaPoints.Add(new Point(width, height));

        var area = new Polygon
        {
            Points = areaPoints,
            Fill = areaBrush
        };
        canvas.Children.Add(area);

        var polyline = new Polyline
        {
            Points = linePoints,
            Stroke = accentBrush,
            StrokeThickness = 2
        };
        canvas.Children.Add(polyline);
    }

    private void UpdateSelectedTaskDetails()
    {
        if (TaskGrid.SelectedItem is not DownloadTaskItem task)
        {
            SetTextIfChanged(SelectedTaskInfoText, "请选择一个下载任务查看各线程分块实时进度");
            ChunkCanvas.Children.Clear();
            if (_chunkRows.Count > 0)
                _chunkRows.Clear();
            return;
        }

        SetTextIfChanged(
            SelectedTaskInfoText,
            $"{task.FileName}  |  {DownloadTaskItem.FormatBytes(task.DownloadedBytes)} / {task.TotalSizeDisplay}  |  {task.StatusDisplay}  |  {task.FullPath}");

        var snapshot = task.SnapshotChunks();
        ChunkDisplayRow.SyncCollection(_chunkRows, snapshot);
        DrawChunkBar(task.TotalSize, snapshot);
    }

    private void DrawChunkBar(long totalSize, List<ChunkState> chunks)
    {
        ChunkCanvas.Children.Clear();
        double width = ChunkCanvas.ActualWidth;
        double height = ChunkCanvas.ActualHeight;
        if (width <= 2 || height <= 2 || totalSize <= 0 || chunks.Count == 0)
            return;

        var dividerBrush = ThemeManager.IsDarkMode ? DarkDividerBrush : Brushes.White;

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
                    Fill = ChunkPaletteBrushes[i % ChunkPaletteBrushes.Length]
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
                    Stroke = dividerBrush,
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

    private void OpenAddDownloadDialog(string? initialUrl)
    {
        var dlg = new AddDownloadWindow(_manager.Settings, initialUrl) { Owner = this };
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
        catch { }

        OpenAddDownloadDialog(clipUrl);
    }

    private void RowTogglePauseResume_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DownloadTaskItem item })
        {
            if (item.IsActive)
                _manager.PauseTask(item);
            else if (item.CanTogglePauseResume)
                _manager.StartOrQueueTask(item);
        }
    }

    private void RowOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DownloadTaskItem item })
            OpenItemFolder(item);
    }

    private async void RowDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DownloadTaskItem item })
        {
            await _manager.DeleteTaskAsync(item, deleteFiles: false);
            _uiStateDirty = true;
            RefreshCountsAndEmptyState();
            ShowToast($"已移除任务：{item.FileName}");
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

    private void PauseAll_Click(object sender, RoutedEventArgs e)
    {
        _manager.PauseAll();
        ShowToast("已暂停全部活动任务");
    }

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
            ShowToast("该任务已下载完成，无需刷新地址");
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
            ShowToast("已更新下载地址并恢复续传");
        }
    }

    private async void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedTasks();
        if (selected.Count == 0) return;
        foreach (var item in selected)
            await _manager.DeleteTaskAsync(item, deleteFiles: false);
        _uiStateDirty = true;
        RefreshCountsAndEmptyState();
        ShowToast($"已移除 {selected.Count} 个任务");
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
        _uiStateDirty = true;
        RefreshCountsAndEmptyState();
        ShowToast($"已删除 {selected.Count} 个任务及本地文件");
    }

    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (TaskGrid.SelectedItem is not DownloadTaskItem item) return;
        if (!File.Exists(item.FullPath))
        {
            ShowToast("文件尚未完成或已被移动");
            return;
        }
        Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
    }

    private void OpenItemFolder(DownloadTaskItem item)
    {
        if (File.Exists(item.FullPath))
            Process.Start("explorer.exe", $"/select,\"{item.FullPath}\"");
        else if (Directory.Exists(item.SaveDirectory))
            Process.Start(new ProcessStartInfo(item.SaveDirectory) { UseShellExecute = true });
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (TaskGrid.SelectedItem is DownloadTaskItem item)
            OpenItemFolder(item);
    }

    private void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        if (TaskGrid.SelectedItem is DownloadTaskItem item)
        {
            _lastClipboardUrl = item.Url.Trim();
            Clipboard.SetText(item.Url);
            ShowToast("已复制下载链接到剪贴板");
        }
    }

    private void VerifyHash_Click(object sender, RoutedEventArgs e)
    {
        if (TaskGrid.SelectedItem is not DownloadTaskItem item) return;
        if (!File.Exists(item.FullPath))
        {
            ShowToast("文件尚未完成或不存在，无法校验哈希");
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
            _uiStateDirty = true;
            ShowToast("设置已保存生效");
        }
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        CheckUpdateText.Text = "检查中...";
        AppendLog("正在检查 GitHub 最新发行版...");

        try
        {
            var checker = new UpdateChecker();
            var result = await checker.CheckLatestReleaseAsync(
                proxyAddress: _manager.Settings.GetProxyAddress(),
                proxyUsername: _manager.Settings.ProxyUsername,
                proxyPassword: _manager.Settings.ProxyPassword);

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
                ShowToast($"当前已是最新版本 (v{result.CurrentVersion})");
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
            CheckUpdateText.Text = "检查更新";
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private void AppendLog(string message)
    {
        var entry = $"[{DateTime.Now:HH:mm:ss}] {message}";
        _logEntries.Add(entry);
        while (_logEntries.Count > MaxLogLines)
            _logEntries.RemoveAt(0);

        if (IsVisible && WindowState != WindowState.Minimized && !_isDetailCollapsed && DetailTabControl.SelectedIndex == 2)
            LogListBox.ScrollIntoView(entry);
    }

    private void CopySelectedLog_Click(object sender, RoutedEventArgs e)
    {
        if (LogListBox.SelectedItem is string line)
        {
            Clipboard.SetText(line);
            ShowToast("已复制选中日志");
        }
    }

    private void CopyAllLog_Click(object sender, RoutedEventArgs e)
    {
        if (_logEntries.Count > 0)
        {
            Clipboard.SetText(string.Join(Environment.NewLine, _logEntries));
            ShowToast("已复制全部运行日志");
        }
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e)
    {
        _logEntries.Clear();
        ShowToast("日志已清空");
    }
}
