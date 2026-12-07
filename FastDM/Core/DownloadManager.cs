using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using FastDM.Models;

namespace FastDM.Core;

public sealed class DownloadManager : IDisposable
{
    private sealed record ActiveDownloadHandle(CancellationTokenSource Cts, Task WorkerTask);

    private static readonly JsonSerializerOptions SaveJsonOptions = new();

    private readonly DownloadEngine _engine = new();
    private readonly ConcurrentDictionary<string, ActiveDownloadHandle> _activeDownloads = new();
    private readonly object _saveLock = new();
    private readonly string _tasksPath;
    private readonly int _saveDebounceMs;
    private readonly Timer _debouncedSaveTimer;
    private int _saveScheduled;
    private int _saveCount;
    private int _disposed;

    public ObservableCollection<DownloadTaskItem> Tasks { get; } = new();
    public object TasksSyncRoot { get; } = new();
    public AppSettings Settings { get; private set; }
    public BandwidthLimiter GlobalLimiter { get; }
    public int SaveCount => Volatile.Read(ref _saveCount);

    public event Action<string>? LogReceived;
    public event Action<DownloadTaskItem>? TaskUpdated;

    public DownloadManager(AppSettings? settings = null, string? tasksPath = null, int saveDebounceMs = 1000)
    {
        Settings = settings ?? AppSettings.Load();
        _tasksPath = tasksPath ?? Path.Combine(AppSettings.GetDataDirectory(), "tasks.json");
        _saveDebounceMs = Math.Max(50, saveDebounceMs);
        _debouncedSaveTimer = new Timer(_ => FlushDebouncedSave(), null, Timeout.Infinite, Timeout.Infinite);
        GlobalLimiter = new BandwidthLimiter(Math.Max(0, Settings.MaxGlobalSpeedKBps) * 1024L);
        LoadTasks();
    }

    public int ActiveDownloadCount => _activeDownloads.Count;

    public int QueuedCount
    {
        get
        {
            lock (TasksSyncRoot)
            {
                return Tasks.Count(t => t.Status == DownloadStatus.Queued);
            }
        }
    }

    public List<DownloadTaskItem> SnapshotTasks()
    {
        lock (TasksSyncRoot)
        {
            return Tasks.ToList();
        }
    }

    public bool IsPathOwnedByOtherTask(string fullPath, string taskId)
    {
        var normalized = Path.GetFullPath(fullPath);
        lock (TasksSyncRoot)
        {
            foreach (var t in Tasks)
            {
                if (string.Equals(t.Id, taskId, StringComparison.Ordinal) || t.Status == DownloadStatus.Completed)
                    continue;
                if (string.IsNullOrWhiteSpace(t.SaveDirectory) || string.IsNullOrWhiteSpace(t.FileName))
                    continue;
                if (string.Equals(Path.GetFullPath(t.FullPath), normalized, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }

    public DownloadTaskItem? FindDuplicateTask(string url)
    {
        var normalized = (url ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(normalized))
            return null;
        lock (TasksSyncRoot)
        {
            return Tasks.FirstOrDefault(t => string.Equals(t.Url.Trim(), normalized, StringComparison.OrdinalIgnoreCase));
        }
    }

    public DownloadTaskItem AddTask(
        string url,
        string? saveDirectory = null,
        string? fileName = null,
        int? threadCount = null,
        Dictionary<string, string>? extraHeaders = null,
        bool autoStart = true,
        bool? organizeByCategory = null)
    {
        bool useDefaultDir = string.IsNullOrWhiteSpace(saveDirectory);
        var dir = useDefaultDir ? Settings.DefaultSaveDirectory : saveDirectory!.Trim();
        bool autoDetect = string.IsNullOrWhiteSpace(fileName);
        var name = autoDetect
            ? DownloadEngine.ExtractFileName(url)
            : DownloadEngine.SanitizeFileName(fileName!);

        bool shouldOrganize = organizeByCategory ?? (Settings.OrganizeByCategory && useDefaultDir);

        var item = new DownloadTaskItem
        {
            Url = url.Trim(),
            SaveDirectory = dir,
            FileName = name,
            AutoDetectFileName = autoDetect,
            OrganizeByCategory = shouldOrganize,
            ThreadCount = Math.Clamp(threadCount ?? Settings.DefaultThreads, 1, 64),
            ExtraHeaders = extraHeaders is not null ? new Dictionary<string, string>(extraHeaders) : new(),
            Status = autoStart ? DownloadStatus.Queued : DownloadStatus.Paused
        };

        lock (TasksSyncRoot)
        {
            Tasks.Insert(0, item);
        }
        SaveTasks();
        LogReceived?.Invoke($"新增任务：{item.FileName} ({item.Url})");

        if (autoStart)
            StartOrQueueTask(item);

        return item;
    }

    public void StartOrQueueTask(DownloadTaskItem item)
    {
        if (item.Status == DownloadStatus.Completed || _activeDownloads.ContainsKey(item.Id))
            return;

        if (_activeDownloads.Count >= Math.Max(1, Settings.MaxConcurrentDownloads))
        {
            item.Status = DownloadStatus.Queued;
            item.StatusMessage = string.Empty;
            TaskUpdated?.Invoke(item);
            SaveTasks();
            return;
        }

        var cts = new CancellationTokenSource();
        var options = new EngineOptions(
            ProxyAddress: Settings.GetProxyAddress(),
            ProxyUsername: Settings.ProxyUsername,
            ProxyPassword: Settings.ProxyPassword,
            NoProxy: false,
            MaxRetries: Settings.MaxRetries,
            TimeoutSeconds: Settings.TimeoutSeconds,
            BandwidthLimiter: GlobalLimiter,
            IsPathOccupiedByOtherTask: IsPathOwnedByOtherTask);

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = new ActiveDownloadHandle(cts, tcs.Task);
        if (!_activeDownloads.TryAdd(item.Id, handle))
        {
            cts.Dispose();
            tcs.TrySetResult();
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _engine.DownloadAsync(
                    item,
                    options,
                    onProgress: t => TaskUpdated?.Invoke(t),
                    onLog: msg => LogReceived?.Invoke(msg),
                    onCheckpointDirty: RequestSaveTasks,
                    ct: cts.Token);
            }
            catch (OperationCanceledException)
            {
                // 已在引擎内设置为 Paused
            }
            catch
            {
                // 已在引擎内设置为 Error
            }
            finally
            {
                _activeDownloads.TryRemove(item.Id, out _);
                cts.Dispose();
                SaveTasks();
                tcs.TrySetResult();
                TryStartQueuedTasks();
            }
        });
    }

    public void PauseTask(DownloadTaskItem item)
    {
        if (_activeDownloads.TryGetValue(item.Id, out var handle))
        {
            handle.Cts.Cancel();
        }
        else if (item.Status == DownloadStatus.Queued)
        {
            item.Status = DownloadStatus.Paused;
            TaskUpdated?.Invoke(item);
            SaveTasks();
        }
    }

    public async Task PauseTaskAsync(DownloadTaskItem item)
    {
        if (_activeDownloads.TryGetValue(item.Id, out var handle))
        {
            try { handle.Cts.Cancel(); } catch { }
            await handle.WorkerTask;
        }
        else if (item.Status == DownloadStatus.Queued)
        {
            item.Status = DownloadStatus.Paused;
            TaskUpdated?.Invoke(item);
            SaveTasks();
        }
    }

    public void PauseAll()
    {
        foreach (var item in SnapshotTasks())
            PauseTask(item);
    }

    public async Task PauseAllAsync()
    {
        var tasks = new List<Task>();
        foreach (var item in SnapshotTasks())
            tasks.Add(PauseTaskAsync(item));
        await Task.WhenAll(tasks);
        SaveTasks();
    }

    public async Task DeleteTaskAsync(DownloadTaskItem item, bool deleteFiles)
    {
        await PauseTaskAsync(item);
        lock (TasksSyncRoot)
        {
            Tasks.Remove(item);
        }

        if (deleteFiles)
        {
            TryDeleteFile(item.TempPath);
            TryDeleteFile(item.FullPath);
        }
        else
        {
            TryDeleteFile(item.TempPath);
        }

        SaveTasks();
        LogReceived?.Invoke($"已删除任务：{item.FileName}");
    }

    public async Task RestartTaskAsync(DownloadTaskItem item)
    {
        await PauseTaskAsync(item);
        TryDeleteFile(item.TempPath);
        lock (item.ChunksSyncRoot)
        {
            item.Chunks.Clear();
        }
        item.DownloadedBytes = 0;
        item.Status = DownloadStatus.Queued;
        item.StatusMessage = string.Empty;
        SaveTasks();
        StartOrQueueTask(item);
    }

    public async Task RefreshTaskAddressAsync(
        DownloadTaskItem item,
        string newUrl,
        string? newCookie = null,
        string? newReferer = null,
        bool autoResume = true)
    {
        await PauseTaskAsync(item);
        item.Url = newUrl.Trim();
        // 刷新临时签名链接时清除旧 ETag/LastModified，以便新地址能继续续传已有 .fastdm 断点
        item.ETag = null;
        item.LastModified = null;
        item.StatusMessage = string.Empty;

        if (!string.IsNullOrWhiteSpace(newCookie))
            item.ExtraHeaders["Cookie"] = newCookie.Trim();
        if (!string.IsNullOrWhiteSpace(newReferer))
            item.ExtraHeaders["Referer"] = newReferer.Trim();

        item.Status = DownloadStatus.Paused;
        SaveTasks();
        LogReceived?.Invoke($"[{item.FileName}] 已刷新下载地址：{item.Url}");

        if (autoResume)
            StartOrQueueTask(item);
    }

    public void UpdateSettings(AppSettings settings, bool persist = true)
    {
        Settings = settings;
        GlobalLimiter.MaxBytesPerSecond = Math.Max(0, Settings.MaxGlobalSpeedKBps) * 1024L;
        if (persist)
            Settings.Save();
        var limitDesc = Settings.MaxGlobalSpeedKBps > 0 ? $"{Settings.MaxGlobalSpeedKBps} KB/s" : "不限速";
        LogReceived?.Invoke(
            $"设置已保存（线程数: {Settings.DefaultThreads}, 最大并发: {Settings.MaxConcurrentDownloads}, 全局限速: {limitDesc}, 代理: {Settings.GetProxyAddress() ?? "直连/系统默认"}, 浏览器接管端口: {Settings.BridgePort}）");
        TryStartQueuedTasks();
    }

    private void TryStartQueuedTasks()
    {
        int limit = Math.Max(1, Settings.MaxConcurrentDownloads);
        while (_activeDownloads.Count < limit)
        {
            DownloadTaskItem? next;
            lock (TasksSyncRoot)
            {
                next = Tasks.LastOrDefault(t => t.Status == DownloadStatus.Queued && !_activeDownloads.ContainsKey(t.Id));
            }
            if (next is null)
                break;

            StartOrQueueTask(next);
            if (!_activeDownloads.ContainsKey(next.Id))
                break;
        }
    }

    private void LoadTasks()
    {
        if (!File.Exists(_tasksPath))
            return;
        try
        {
            var json = File.ReadAllText(_tasksPath);
            var list = JsonSerializer.Deserialize<List<DownloadTaskItem>>(json);
            if (list is null) return;
            lock (TasksSyncRoot)
            {
                foreach (var item in list)
                {
                    if (item.Status is DownloadStatus.Downloading or DownloadStatus.Connecting or DownloadStatus.Reconnecting or DownloadStatus.Queued)
                        item.Status = DownloadStatus.Paused;
                    Tasks.Add(item);
                }
            }
        }
        catch
        {
            // 忽略损坏的历史文件
        }
    }

    /// <summary>
    /// 合并高频断点存盘请求（防抖节流）：同一时间窗内多次触发仅落盘一次，降低多任务并发磁盘写放大。
    /// </summary>
    public void RequestSaveTasks()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (Interlocked.Exchange(ref _saveScheduled, 1) == 0)
        {
            try
            {
                _debouncedSaveTimer.Change(_saveDebounceMs, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
                Interlocked.Exchange(ref _saveScheduled, 0);
            }
        }
    }

    private void FlushDebouncedSave()
    {
        if (Interlocked.Exchange(ref _saveScheduled, 0) == 0)
            return;
        if (Volatile.Read(ref _disposed) != 0)
            return;
        SaveTasks();
    }

    public void SaveTasks()
    {
        Interlocked.Exchange(ref _saveScheduled, 0);
        if (Volatile.Read(ref _disposed) == 0)
        {
            try { _debouncedSaveTimer.Change(Timeout.Infinite, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }

        var currentTasks = SnapshotTasks();
        lock (_saveLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_tasksPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var snapshot = currentTasks.Select(t => new DownloadTaskItem
                {
                    Id = t.Id,
                    Url = t.Url,
                    SaveDirectory = t.SaveDirectory,
                    FileName = t.FileName,
                    ThreadCount = t.ThreadCount,
                    AutoDetectFileName = t.AutoDetectFileName,
                    OrganizeByCategory = t.OrganizeByCategory,
                    ExtraHeaders = new Dictionary<string, string>(t.ExtraHeaders),
                    ETag = t.ETag,
                    LastModified = t.LastModified,
                    CreatedAt = t.CreatedAt,
                    TotalSize = t.TotalSize,
                    DownloadedBytes = t.DownloadedBytes,
                    SupportsRange = t.SupportsRange,
                    Status = t.Status,
                    StatusMessage = t.StatusMessage,
                    Chunks = t.SnapshotChunks()
                }).ToList();

                var json = JsonSerializer.Serialize(snapshot, SaveJsonOptions);
                var tmp = _tasksPath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, _tasksPath, overwrite: true);
                Interlocked.Increment(ref _saveCount);
            }
            catch
            {
                // 忽略瞬时 I/O 异常
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _debouncedSaveTimer.Dispose();
        SaveTasks();
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 忽略文件占用
        }
    }
}
