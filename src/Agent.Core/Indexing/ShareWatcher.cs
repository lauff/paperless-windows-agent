namespace PaperlessAgent.Core.Indexing;

/// <summary>
/// Watches one share with <see cref="FileSystemWatcher"/> and reports debounced batches of
/// touched native paths. A buffer overflow or watcher error requests a full rescan
/// (batch = null). Purely observational: never touches files.
/// </summary>
public sealed class ShareWatcher : IDisposable
{
    private readonly FileSystemWatcher _watcher;
    private readonly Func<IReadOnlyCollection<string>?, Task> _onBatch;
    private readonly TimeSpan _quiet;
    private readonly TimeSpan _maxDelay;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private readonly ITimer _timer;
    private bool _rescan;
    private DateTimeOffset? _firstEvent;
    private bool _disposed;

    public ShareWatcher(
        IndexedShare share,
        Func<IReadOnlyCollection<string>?, Task> onBatch,
        TimeSpan? quiet = null,
        TimeSpan? maxDelay = null,
        TimeProvider? time = null)
    {
        Share = share;
        _onBatch = onBatch;
        _quiet = quiet ?? TimeSpan.FromSeconds(1);
        _maxDelay = maxDelay ?? TimeSpan.FromSeconds(10);
        _time = time ?? TimeProvider.System;
        _timer = _time.CreateTimer(_ => Flush(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        _watcher = new FileSystemWatcher(share.FullRoot)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size
                           | NotifyFilters.LastWrite | NotifyFilters.Attributes | NotifyFilters.CreationTime,
        };
        _watcher.Created += (_, e) => Touch(e.FullPath);
        _watcher.Changed += (_, e) => Touch(e.FullPath);
        _watcher.Deleted += (_, e) => Touch(e.FullPath);
        _watcher.Renamed += (_, e) => Touch(e.OldFullPath, e.FullPath);
        _watcher.Error += (_, _) => RequestRescan();
    }

    public IndexedShare Share { get; }

    public void Start() => _watcher.EnableRaisingEvents = true;

    /// <summary>Queues paths as if the watcher had reported them (also used by tests).</summary>
    public void Touch(params string[] paths)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            foreach (var path in paths)
            {
                _pending.Add(path);
            }

            Schedule();
        }
    }

    /// <summary>Requests a full rescan (overflow, error).</summary>
    public void RequestRescan()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _rescan = true;
            _pending.Clear();
            Schedule();
        }
    }

    private void Schedule()
    {
        var now = _time.GetUtcNow();
        _firstEvent ??= now;
        var due = _quiet;
        var remaining = _firstEvent.Value + _maxDelay - now;
        if (remaining < due)
        {
            due = remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
        }

        _timer.Change(due, Timeout.InfiniteTimeSpan);
    }

    private void Flush()
    {
        IReadOnlyCollection<string>? batch;
        lock (_gate)
        {
            if (_disposed || (!_rescan && _pending.Count == 0))
            {
                return;
            }

            batch = _rescan ? null : _pending.ToArray();
            _pending.Clear();
            _rescan = false;
            _firstEvent = null;
        }

        _ = _onBatch(batch);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
        _timer.Dispose();
    }
}
