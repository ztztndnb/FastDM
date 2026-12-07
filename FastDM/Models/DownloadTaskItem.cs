using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace FastDM.Models;

public enum DownloadStatus
{
    Queued,
    Connecting,
    Downloading,
    Reconnecting,
    Paused,
    Completed,
    Error
}

public enum FileCategory
{
    All,
    Compressed,
    Programs,
    Video,
    Documents,
    Other
}

public sealed class DownloadTaskItem : INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Url { get; set; } = string.Empty;
    public string SaveDirectory { get; set; } = string.Empty;
    public int ThreadCount { get; set; } = 8;
    public bool AutoDetectFileName { get; set; }
    public bool OrganizeByCategory { get; set; }
    public Dictionary<string, string> ExtraHeaders { get; set; } = new();
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public List<ChunkState> Chunks { get; set; } = new();

    [JsonIgnore]
    public object ChunksSyncRoot { get; } = new();

    public List<ChunkState> SnapshotChunks()
    {
        lock (ChunksSyncRoot)
        {
            return Chunks.Select(c => new ChunkState
            {
                Index = c.Index,
                Start = c.Start,
                End = c.End,
                Current = c.Current,
                Status = c.Status
            }).ToList();
        }
    }

    private string _fileName = string.Empty;
    private long _totalSize = -1;
    private long _downloadedBytes;
    private double _speedBytesPerSec;
    private double? _etaSeconds;
    private bool _supportsRange;
    private DownloadStatus _status = DownloadStatus.Queued;
    private string _statusMessage = string.Empty;

    public string FileName
    {
        get => _fileName;
        set
        {
            if (SetField(ref _fileName, value))
            {
                OnPropertyChanged(nameof(Category));
                OnPropertyChanged(nameof(FileTypeTag));
            }
        }
    }

    public long TotalSize
    {
        get => _totalSize;
        set
        {
            if (SetField(ref _totalSize, value))
            {
                OnPropertyChanged(nameof(TotalSizeDisplay));
                OnPropertyChanged(nameof(ProgressPercent));
                OnPropertyChanged(nameof(ProgressDisplay));
                OnPropertyChanged(nameof(SubtitleDisplay));
            }
        }
    }

    public long DownloadedBytes
    {
        get => _downloadedBytes;
        set
        {
            if (SetField(ref _downloadedBytes, value))
            {
                OnPropertyChanged(nameof(ProgressPercent));
                OnPropertyChanged(nameof(ProgressDisplay));
                OnPropertyChanged(nameof(SubtitleDisplay));
            }
        }
    }

    [JsonIgnore]
    public double SpeedBytesPerSec
    {
        get => _speedBytesPerSec;
        set
        {
            if (SetField(ref _speedBytesPerSec, value))
                OnPropertyChanged(nameof(SpeedDisplay));
        }
    }

    [JsonIgnore]
    public double? EtaSeconds
    {
        get => _etaSeconds;
        set
        {
            if (SetField(ref _etaSeconds, value))
                OnPropertyChanged(nameof(EtaDisplay));
        }
    }

    public bool SupportsRange
    {
        get => _supportsRange;
        set
        {
            if (SetField(ref _supportsRange, value))
                OnPropertyChanged(nameof(ResumableDisplay));
        }
    }

    public DownloadStatus Status
    {
        get => _status;
        set
        {
            if (SetField(ref _status, value))
            {
                OnPropertyChanged(nameof(StatusDisplay));
                OnPropertyChanged(nameof(IsActive));
                OnPropertyChanged(nameof(CanTogglePauseResume));
                OnPropertyChanged(nameof(SpeedDisplay));
                OnPropertyChanged(nameof(EtaDisplay));
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set
        {
            if (SetField(ref _statusMessage, value))
                OnPropertyChanged(nameof(StatusDisplay));
        }
    }

    [JsonIgnore]
    public string FullPath => Path.Combine(SaveDirectory, string.IsNullOrWhiteSpace(FileName) ? "download.bin" : FileName);

    [JsonIgnore]
    public string TempPath => FullPath + ".fastdm";

    [JsonIgnore]
    public double ProgressPercent =>
        TotalSize > 0
            ? Math.Min(100.0, DownloadedBytes * 100.0 / TotalSize)
            : (Status == DownloadStatus.Completed ? 100.0 : 0.0);

    [JsonIgnore]
    public string ProgressDisplay =>
        TotalSize > 0
            ? $"{ProgressPercent:F1}%"
            : (Status == DownloadStatus.Completed ? "100%" : FormatBytes(DownloadedBytes));

    [JsonIgnore]
    public string TotalSizeDisplay => TotalSize >= 0 ? FormatBytes(TotalSize) : "未知";

    [JsonIgnore]
    public string SpeedDisplay =>
        Status is DownloadStatus.Downloading or DownloadStatus.Reconnecting && SpeedBytesPerSec > 0
            ? $"{FormatBytes(SpeedBytesPerSec)}/s"
            : "-";

    [JsonIgnore]
    public string EtaDisplay
    {
        get
        {
            if (Status != DownloadStatus.Downloading || EtaSeconds is null or < 0)
                return "-";
            var ts = TimeSpan.FromSeconds(Math.Min(EtaSeconds.Value, 99 * 3600));
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}h {ts.Minutes:D2}m {ts.Seconds:D2}s"
                : ts.TotalMinutes >= 1
                    ? $"{ts.Minutes}m {ts.Seconds:D2}s"
                    : $"{ts.Seconds}s";
        }
    }

    [JsonIgnore]
    public string ResumableDisplay => SupportsRange ? "是" : "否";

    [JsonIgnore]
    public string StatusDisplay => Status switch
    {
        DownloadStatus.Queued => "排队中",
        DownloadStatus.Connecting => "连接中...",
        DownloadStatus.Downloading => "正在下载",
        DownloadStatus.Reconnecting => string.IsNullOrEmpty(StatusMessage) ? "断点重连中..." : StatusMessage,
        DownloadStatus.Paused => "已暂停",
        DownloadStatus.Completed => "已完成",
        DownloadStatus.Error => string.IsNullOrEmpty(StatusMessage) ? "下载失败" : $"失败: {StatusMessage}",
        _ => Status.ToString()
    };

    [JsonIgnore]
    public FileCategory Category => ClassifyCategory(FileName);

    [JsonIgnore]
    public bool IsActive => Status is DownloadStatus.Downloading or DownloadStatus.Connecting or DownloadStatus.Reconnecting or DownloadStatus.Queued;

    [JsonIgnore]
    public bool CanTogglePauseResume => Status != DownloadStatus.Completed;

    [JsonIgnore]
    public string FileTypeTag
    {
        get
        {
            var ext = Path.GetExtension(FileName).TrimStart('.').ToUpperInvariant();
            if (string.IsNullOrEmpty(ext))
                return "FILE";
            return ext.Length > 4 ? ext[..4] : ext;
        }
    }

    [JsonIgnore]
    public string SubtitleDisplay
    {
        get
        {
            string host = string.Empty;
            if (Uri.TryCreate(Url, UriKind.Absolute, out var uri))
                host = uri.Host;
            var sizeInfo = TotalSize > 0
                ? $"{FormatBytes(DownloadedBytes)} / {FormatBytes(TotalSize)}"
                : FormatBytes(DownloadedBytes);
            return string.IsNullOrEmpty(host) ? sizeInfo : $"{sizeInfo} | {host}";
        }
    }

    public static FileCategory ClassifyCategory(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".bz2" or ".xz" or ".zst" => FileCategory.Compressed,
            ".exe" or ".msi" or ".msix" or ".dmg" or ".pkg" or ".deb" or ".rpm" or ".apk" or ".iso" => FileCategory.Programs,
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".flv" or ".webm" or ".m4v" or ".ts" => FileCategory.Video,
            ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt" or ".md" or ".csv" or ".epub" => FileCategory.Documents,
            _ => FileCategory.Other
        };
    }

    public static string FormatBytes(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = Math.Max(0, bytes);
        int idx = 0;
        while (value >= 1024 && idx < units.Length - 1)
        {
            value /= 1024;
            idx++;
        }
        return idx == 0 ? $"{(long)value} B" : $"{value:F2} {units[idx]}";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void NotifyChunksUpdated() => OnPropertyChanged(nameof(Chunks));

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}
