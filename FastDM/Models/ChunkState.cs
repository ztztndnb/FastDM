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
