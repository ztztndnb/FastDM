using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using FastDM.Models;

namespace FastDM.Core;

public sealed class DownloadManager
{
    private readonly DownloadEngine _engine = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeCts = new();
    private readonly object _saveLock = new();
    private readonly string _tasksPath;

    public ObservableCollection<DownloadTaskItem> Tasks { get; } = new();
    public AppSettings Settings { get; private set; }

    public event Action<string>? LogReceived;
    public event Action<DownloadTaskItem>? TaskUpdated;

    public DownloadManager(AppSettings? settings = null, string? tasksPath = null)
    {
        Settings = settings ?? AppSettings.Load();
        _tasksPath = tasksPath ?? Path.Combine(AppSettings.GetDataDirectory(), "tasks.json");
        LoadTasks();
    }

    public int ActiveDownloadCount => _activeCts.Count;

    public DownloadTaskItem? FindDuplicateTask(string url)
    {
        var normalized = (url ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(normalized))
            return null;
        return Tasks.FirstOrDefault(t => string.Equals(t.Url.Trim(), normalized, StringComparison.OrdinalIgnoreCase));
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

        Tasks.Insert(0, item);
        SaveTasks();
        LogReceived?.Invoke($"新增任务：{item.FileName} ({item.Url})");

        if (autoStart)
            StartOrQueueTask(item);

        return item;
    }

    public void StartOrQueueTask(DownloadTaskItem item)
    {
        if (item.Status == DownloadStatus.Completed || _activeCts.ContainsKey(item.Id))
            return;

        if (_activeCts.Count >= Math.Max(1, Settings.MaxConcurrentDownloads))
        {
            item.Status = DownloadStatus.Queued;
            item.StatusMessage = string.Empty;
            TaskUpdated?.Invoke(item);
            SaveTasks();
            return;
        }

        var cts = new CancellationTokenSource();
        if (!_activeCts.TryAdd(item.Id, cts))
        {
            cts.Dispose();
            return;
        }

        var options = new EngineOptions(
            ProxyAddress: Settings.GetProxyAddress(),
            NoProxy: false,
            MaxRetries: Settings.MaxRetries,
            TimeoutSeconds: Settings.TimeoutSeconds);

        _ = Task.Run(async () =>
        {
            try
            {
                await _engine.DownloadAsync(
                    item,
                    options,
                    onProgress: t => TaskUpdated?.Invoke(t),
                    onLog: msg => LogReceived?.Invoke(msg),
                    onCheckpointDirty: SaveTasks,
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
                _activeCts.TryRemove(item.Id, out _);
                cts.Dispose();
                SaveTasks();
                TryStartNextQueued();
            }
        });
    }

    public void PauseTask(DownloadTaskItem item)
    {
        if (_activeCts.TryGetValue(item.Id, out var cts))
        {
            cts.Cancel();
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
        foreach (var item in Tasks.ToList())
            PauseTask(item);
    }

    public void DeleteTask(DownloadTaskItem item, bool deleteFiles)
    {
        PauseTask(item);
        Tasks.Remove(item);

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

    public void RestartTask(DownloadTaskItem item)
    {
        PauseTask(item);
        TryDeleteFile(item.TempPath);
        item.Chunks.Clear();
        item.DownloadedBytes = 0;
        item.Status = DownloadStatus.Queued;
        item.StatusMessage = string.Empty;
        SaveTasks();
        StartOrQueueTask(item);
    }

    public void UpdateSettings(AppSettings settings)
    {
        Settings = settings;
        Settings.Save();
        LogReceived?.Invoke(
            $"设置已保存（线程数: {Settings.DefaultThreads}, 代理: {Settings.GetProxyAddress() ?? "直连/系统默认"}, 浏览器接管端口: {Settings.BridgePort}）");
    }

    private void TryStartNextQueued()
    {
        var next = Tasks.LastOrDefault(t => t.Status == DownloadStatus.Queued && !_activeCts.ContainsKey(t.Id));
        if (next is not null)
            StartOrQueueTask(next);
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
            foreach (var item in list)
            {
                // 上次退出时未完成的任务恢复为已暂停，等待用户一键继续
                if (item.Status is DownloadStatus.Downloading or DownloadStatus.Connecting or DownloadStatus.Reconnecting or DownloadStatus.Queued)
                    item.Status = DownloadStatus.Paused;
                Tasks.Add(item);
            }
        }
        catch
        {
            // 忽略损坏的历史文件
        }
    }

    public void SaveTasks()
    {
        lock (_saveLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_tasksPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                var snapshot = Tasks.ToList();
                var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
                var tmp = _tasksPath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, _tasksPath, overwrite: true);
            }
            catch
            {
                // 忽略瞬时 I/O 异常
            }
        }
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
