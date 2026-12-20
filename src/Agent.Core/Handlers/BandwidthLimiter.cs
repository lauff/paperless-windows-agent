namespace PaperlessAgent.Core.Handlers;

/// <summary>
/// Shared rate limit for stream data (downloads and uploads together). The rate is read on
/// every call, so a change of settings or of the network (metered or not) applies at once.
/// A rate of 0 or less means unlimited.
/// </summary>
public sealed class BandwidthLimiter
{
    private readonly Func<long> _bytesPerSecond;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private DateTimeOffset _next = DateTimeOffset.MinValue;

    public BandwidthLimiter(Func<long> bytesPerSecond, TimeProvider? time = null)
    {
        _bytesPerSecond = bytesPerSecond;
        _time = time ?? TimeProvider.System;
    }

    public static BandwidthLimiter Unlimited { get; } = new(() => 0);

    public long BytesPerSecond => _bytesPerSecond();

    /// <summary>Waits until <paramref name="bytes"/> may be sent or acknowledged.</summary>
    public Task WaitAsync(int bytes, CancellationToken cancellationToken)
    {
        var rate = _bytesPerSecond();
        if (rate <= 0 || bytes <= 0)
        {
            return Task.CompletedTask;
        }

        TimeSpan delay;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var start = _next > now ? _next : now;
            _next = start + TimeSpan.FromSeconds((double)bytes / rate);
            delay = start - now;
        }

        return delay > TimeSpan.Zero ? Task.Delay(delay, _time, cancellationToken) : Task.CompletedTask;
    }
}
