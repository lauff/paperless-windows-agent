namespace PaperlessAgent.Core.Handlers;

/// <summary>
/// Credit-based flow control for one outgoing stream: the sender never has more unacknowledged
/// bytes in flight than the receiver granted.
/// </summary>
public sealed class CreditGate
{
    private readonly Lock _gate = new();
    private long _available;
    private TaskCompletionSource? _waiter;

    public CreditGate(long initial) => _available = initial;

    public long Available
    {
        get
        {
            lock (_gate)
            {
                return _available;
            }
        }
    }

    public void Grant(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        TaskCompletionSource? waiter;
        lock (_gate)
        {
            _available += bytes;
            waiter = _waiter;
            _waiter = null;
        }

        waiter?.TrySetResult();
    }

    /// <summary>Waits until credit is available and takes up to <paramref name="max"/> bytes of it.</summary>
    public async Task<int> TakeAsync(int max, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task wait;
            lock (_gate)
            {
                if (_available > 0)
                {
                    var take = (int)Math.Min(max, _available);
                    _available -= take;
                    return take;
                }

                _waiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _waiter.Task;
            }

            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
