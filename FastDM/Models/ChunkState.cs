using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace FastDM.Models;

public sealed class ChunkState
{
    private long _end;
    private long _current;

    public int Index { get; set; }
    public long Start { get; set; }

    public long End
    {
        get => Volatile.Read(ref _end);
        set => Volatile.Write(ref _end, value);
    }

    public long Current
    {
        get => Volatile.Read(ref _current);
        set => Volatile.Write(ref _current, value);
    }

    public string Status { get; set; } = "等待";

    [JsonIgnore]
    public long Total => Math.Max(0, End - Start + 1);

    [JsonIgnore]
    public long Downloaded => Math.Max(0, Math.Min(Current, End + 1) - Start);

    [JsonIgnore]
    public long Remaining => Math.Max(0, End - Current + 1);

    [JsonIgnore]
    public bool IsCompleted => Current > End;

    [JsonIgnore]
    public double Percent => Total > 0 ? Math.Min(100.0, Downloaded * 100.0 / Total) : 0.0;

    public long AddCurrent(long delta) => Interlocked.Add(ref _current, delta);
}

/// <summary>
/// 供 WPF 分块明细 DataGrid 原地更新绑定的轻量视图模型，避免定时刷新重建行容器导致滚动位置和选中态丢失。
/// </summary>
public sealed class ChunkDisplayRow : INotifyPropertyChanged
{
    private int _index;
    private long _start;
    private long _current;
    private long _end;
    private double _percent;
    private string _status = string.Empty;

    public int Index
    {
        get => _index;
        private set => SetField(ref _index, value);
    }

    public long Start
    {
        get => _start;
        private set => SetField(ref _start, value);
    }

    public long Current
    {
        get => _current;
        private set => SetField(ref _current, value);
    }

    public long End
    {
        get => _end;
        private set => SetField(ref _end, value);
    }

    public double Percent
    {
        get => _percent;
        private set => SetField(ref _percent, value);
    }

    public string Status
    {
        get => _status;
        private set => SetField(ref _status, value);
    }

    public void UpdateFrom(ChunkState chunk)
    {
        Index = chunk.Index;
        Start = chunk.Start;
        Current = chunk.Current;
        End = chunk.End;
        double roundedPercent = Math.Round(chunk.Percent, 1);
        if (Math.Abs(_percent - roundedPercent) > 0.001)
            Percent = roundedPercent;
        Status = chunk.Status;
    }

    public static void SyncCollection(IList<ChunkDisplayRow> target, IReadOnlyList<ChunkState> snapshot)
    {
        int count = snapshot.Count;
        for (int i = 0; i < count; i++)
        {
            if (i < target.Count)
            {
                target[i].UpdateFrom(snapshot[i]);
            }
            else
            {
                var row = new ChunkDisplayRow();
                row.UpdateFrom(snapshot[i]);
                target.Add(row);
            }
        }

        while (target.Count > count)
            target.RemoveAt(target.Count - 1);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
