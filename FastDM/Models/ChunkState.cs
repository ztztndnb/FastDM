using System.Text.Json.Serialization;

namespace FastDM.Models;

public sealed class ChunkState
{
    public int Index { get; set; }
    public long Start { get; set; }
    public long End { get; set; }
    public long Current { get; set; }
    public string Status { get; set; } = "等待";

    [JsonIgnore]
    public long Total => Math.Max(0, End - Start + 1);

    [JsonIgnore]
    public long Downloaded => Math.Max(0, Math.Min(Current, End + 1) - Start);

    [JsonIgnore]
    public bool IsCompleted => Current > End;

    [JsonIgnore]
    public double Percent => Total > 0 ? Math.Min(100.0, Downloaded * 100.0 / Total) : 0.0;
}
