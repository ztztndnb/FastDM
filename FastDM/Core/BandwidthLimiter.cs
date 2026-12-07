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
    private TaskCompletionSource _limitChangedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public BandwidthLimiter(long maxBytesPerSecond = 0)
    {
        _maxBytesPerSecond = Math.Max(0, maxBytesPerSecond);
        _availableTokens = _maxBytesPerSecond > 0 ? ComputeBurstCap(_maxBytesPerSecond) : 0;
        _lastRefillSeconds = _sw.Elapsed.TotalSeconds;
    }

    public long MaxBytesPerSecond
    {
        get => Volatile.Read(ref _maxBytesPerSecond);
        set
        {
            TaskCompletionSource? toWake = null;
            lock (_lock)
            {
                long oldLimit = _maxBytesPerSecond;
                long newLimit = Math.Max(0, value);
                _maxBytesPerSecond = newLimit;
                _lastRefillSeconds = _sw.Elapsed.TotalSeconds;

                if (newLimit == 0)
                {
                    _availableTokens = 0;
                    if (oldLimit > 0)
                    {
                        toWake = _limitChangedTcs;
                        _limitChangedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                }
                else
                {
                    double cap = ComputeBurstCap(newLimit);
                    if (oldLimit > 0 && newLimit > oldLimit)
                    {
                        // 限速上调时清空旧低速透支债务并立即唤醒正在等待的线程
                        _availableTokens = Math.Clamp(_availableTokens, 0, cap);
                        toWake = _limitChangedTcs;
                        _limitChangedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                    else
                    {
                        _availableTokens = Math.Min(_availableTokens, cap);
                    }
                }
            }

            toWake?.TrySetResult();
        }
    }

    /// <summary>
    /// 根据当前限速返回单次流读取的推荐字节上限，避免低限速多线程下一次透支过大导致长时间卡顿。
    /// </summary>
    public int GetRecommendedReadSize(int maxBufferSize)
    {
        int cappedMax = Math.Max(1024, maxBufferSize);
        long limit = Volatile.Read(ref _maxBytesPerSecond);
        if (limit <= 0)
            return cappedMax;

        long slice = limit / 8;
        return (int)Math.Clamp(slice, 4 * 1024L, cappedMax);
    }

    public async ValueTask WaitAsync(int byteCount, CancellationToken ct)
    {
        if (byteCount <= 0)
            return;

        ct.ThrowIfCancellationRequested();
        int delayMs = 0;
        Task? wakeTask = null;

        lock (_lock)
        {
            long limit = _maxBytesPerSecond;
            if (limit <= 0)
                return;

            double now = _sw.Elapsed.TotalSeconds;
            double elapsed = Math.Max(0, now - _lastRefillSeconds);
            _lastRefillSeconds = now;

            double burstCap = ComputeBurstCap(limit);
            _availableTokens = Math.Min(burstCap, _availableTokens + elapsed * limit);
            _availableTokens -= byteCount;

            if (_availableTokens < 0)
            {
                double waitSeconds = (-_availableTokens) / limit;
                delayMs = (int)Math.Ceiling(waitSeconds * 1000.0);
                wakeTask = _limitChangedTcs.Task;
            }
        }

        if (delayMs > 0)
        {
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delayTask = Task.Delay(delayMs, delayCts.Token);
            var finished = await Task.WhenAny(delayTask, wakeTask!);
            if (finished == wakeTask)
            {
                delayCts.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            else
            {
                await delayTask;
            }
        }
    }

    private static double ComputeBurstCap(long limitBytesPerSec) =>
        Math.Clamp(limitBytesPerSec * 0.25, 4 * 1024.0, 64 * 1024.0);
}
