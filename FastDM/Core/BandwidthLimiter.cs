using System.Diagnostics;

namespace FastDM.Core;

/// <summary>
/// 线程安全的全局异步令牌桶限速器（基于透支预约算法，支持多线程并发与运行时热调整限速值）。
/// </summary>
public sealed class BandwidthLimiter
{
    private readonly object _lock = new();
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private long _maxBytesPerSecond;
    private double _availableTokens;
    private double _lastRefillSeconds;

    public BandwidthLimiter(long maxBytesPerSecond = 0)
    {
        _maxBytesPerSecond = Math.Max(0, maxBytesPerSecond);
        _availableTokens = _maxBytesPerSecond > 0 ? Math.Min(_maxBytesPerSecond * 0.25, 64 * 1024) : 0;
        _lastRefillSeconds = _sw.Elapsed.TotalSeconds;
    }

    public long MaxBytesPerSecond
    {
        get => Volatile.Read(ref _maxBytesPerSecond);
        set
        {
            lock (_lock)
            {
                _maxBytesPerSecond = Math.Max(0, value);
                _availableTokens = _maxBytesPerSecond > 0 ? Math.Min(_availableTokens, _maxBytesPerSecond * 0.25) : 0;
                _lastRefillSeconds = _sw.Elapsed.TotalSeconds;
            }
        }
    }

    public async ValueTask WaitAsync(int byteCount, CancellationToken ct)
    {
        if (byteCount <= 0)
            return;

        ct.ThrowIfCancellationRequested();
        int delayMs = 0;

        lock (_lock)
        {
            long limit = _maxBytesPerSecond;
            if (limit <= 0)
                return;

            double now = _sw.Elapsed.TotalSeconds;
            double elapsed = Math.Max(0, now - _lastRefillSeconds);
            _lastRefillSeconds = now;

            double burstCap = Math.Max(limit * 0.25, 32 * 1024);
            _availableTokens = Math.Min(burstCap, _availableTokens + elapsed * limit);
            _availableTokens -= byteCount;

            if (_availableTokens < 0)
            {
                double waitSeconds = (-_availableTokens) / limit;
                delayMs = (int)Math.Ceiling(waitSeconds * 1000.0);
            }
        }

        if (delayMs > 0)
            await Task.Delay(delayMs, ct);
    }
}
