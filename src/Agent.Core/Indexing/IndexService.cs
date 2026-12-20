using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PaperlessAgent.Core.Hashing;
using PaperlessAgent.Core.Platform;

namespace PaperlessAgent.Core.Indexing;

/// <summary>State of one share in the indexer.</summary>
public enum ShareIndexState
{
    Scanning,
    Ready,
    Unavailable,
    Failed,
}

/// <summary>
/// Keeps the index of all shares current: start scan, one watcher per share, targeted rescans,
/// background hashing. Scans run one at a time. Raises <see cref="ChangesAvailable"/> whenever the
/// journal of a share grew.
/// </summary>
public sealed class IndexService : IDisposable
{
    private readonly IndexDatabase _index;
    private readonly ShareScanner _scanner;
    private readonly HashWorker _hasher;
    private readonly ILogger _logger;
    private readonly bool _watch;
    private readonly SemaphoreSlim _scanLock = new(1, 1);
    private readonly ConcurrentDictionary<string, ShareSlot> _shares = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();

    public IndexService(
        IndexDatabase index,
        IFileIdentityProvider identity,
        ScanOptions? options = null,
        IPowerStatus? power = null,
        ILoggerFactory? loggerFactory = null,
        bool watch = true)
    {
        _index = index;
        _scanner = new ShareScanner(index, identity, options);
        loggerFactory ??= NullLoggerFactory.Instance;
        _logger = loggerFactory.CreateLogger<IndexService>();
        _hasher = new HashWorker(index, ResolveRoot, power, loggerFactory.CreateLogger<HashWorker>());
        _hasher.HashesStored += OnChanged;
        _watch = watch;
    }

    /// <summary>Raised when the journal of a share grew (scan, watcher batch, hashes).</summary>
    public event Action<string>? ChangesAvailable;

    public IndexDatabase Database => _index;

    public HashWorker Hasher => _hasher;

    public int PendingHashes => _hasher.Pending;

    public IReadOnlyDictionary<string, ShareIndexState> States =>
        _shares.ToDictionary(kv => kv.Key, kv => kv.Value.State, StringComparer.Ordinal);

    public IndexedShare? GetShare(string shareId) => _shares.TryGetValue(shareId, out var slot) ? slot.Share : null;

    public void Start() => _hasher.Start();

    /// <summary>
    /// Sets the shares to index. New shares are watched and scanned; removed shares stop being
    /// watched and are dropped from the index (nothing on disk changes).
    /// </summary>
    public async Task SetSharesAsync(IEnumerable<IndexedShare> shares, CancellationToken cancellationToken = default)
    {
        var wanted = shares.ToDictionary(s => s.ShareId, StringComparer.Ordinal);
        foreach (var (id, slot) in _shares.ToArray())
        {
            if (!wanted.TryGetValue(id, out var share) || share.FullRoot != slot.Share.FullRoot)
            {
                _shares.TryRemove(id, out _);
                slot.Dispose();
                if (share is null || share.FullRoot != slot.Share.FullRoot)
                {
                    _index.RemoveShare(id);
                }
            }
        }

        foreach (var known in _index.GetShareIds())
        {
            if (!wanted.ContainsKey(known))
            {
                _index.RemoveShare(known);
            }
        }

        var added = new List<IndexedShare>();
        foreach (var share in wanted.Values)
        {
            if (_shares.ContainsKey(share.ShareId))
            {
                continue;
            }

            var slot = new ShareSlot(share);
            _shares[share.ShareId] = slot;
            _index.EnsureShare(share.ShareId);
            StartWatcher(slot);
            added.Add(share);
        }

        foreach (var share in added)
        {
            await ScanAsync(share.ShareId, null, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Full rescan of a share, or of the given native paths.</summary>
    public async Task<ScanResult?> ScanAsync(string shareId, IReadOnlyCollection<string>? paths, CancellationToken cancellationToken = default)
    {
        if (!_shares.TryGetValue(shareId, out var slot))
        {
            return null;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        await _scanLock.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (!_shares.ContainsKey(shareId))
            {
                return null;
            }

            if (paths is null)
            {
                slot.State = ShareIndexState.Scanning;
            }

            var result = await Task.Run(
                () => paths is null
                    ? _scanner.ScanShare(slot.Share, linked.Token)
                    : _scanner.ScanPaths(slot.Share, paths, linked.Token),
                linked.Token).ConfigureAwait(false);
            slot.State = ShareIndexState.Ready;
            if (paths is null)
            {
                Log.ScanFinished(_logger, shareId, result.Created, result.Modified, result.Moved, result.Deleted, result.Unchanged);
                if (slot.Watcher is null)
                {
                    // The root may have come back (drive plugged in again).
                    StartWatcher(slot);
                }
            }

            if (result.TotalChanges > 0)
            {
                OnChanged(shareId);
                _hasher.Wake();
            }

            return result;
        }
        catch (ShareUnavailableException ex)
        {
            slot.State = ShareIndexState.Unavailable;
            Log.ShareUnavailable(_logger, shareId, ex.Message);
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
#pragma warning disable CA1031 // A failing share must not stop the others; the error is logged and shown.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            slot.State = ShareIndexState.Failed;
            Log.IndexingFailed(_logger, shareId, ex);
            return null;
        }
        finally
        {
            _scanLock.Release();
        }
    }

    /// <summary>Rescans all shares (resume from sleep, network change).</summary>
    public async Task RescanAllAsync(CancellationToken cancellationToken = default)
    {
        foreach (var id in _shares.Keys.ToArray())
        {
            await ScanAsync(id, null, cancellationToken).ConfigureAwait(false);
        }
    }

    private void StartWatcher(ShareSlot slot)
    {
        if (!_watch)
        {
            return;
        }

        try
        {
            var watcher = new ShareWatcher(slot.Share, batch => OnWatcherBatchAsync(slot.Share.ShareId, batch));
            watcher.Start();
            slot.Watcher = watcher;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or PlatformNotSupportedException)
        {
            Log.WatcherFailed(_logger, slot.Share.ShareId, ex.Message);
        }
    }

    private async Task OnWatcherBatchAsync(string shareId, IReadOnlyCollection<string>? batch)
    {
        try
        {
            await ScanAsync(shareId, batch, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private string? ResolveRoot(string shareId) => _shares.TryGetValue(shareId, out var slot) ? slot.Share.FullRoot : null;

    private void OnChanged(string shareId) => ChangesAvailable?.Invoke(shareId);

    private int _disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _stop.Cancel();
        foreach (var slot in _shares.Values)
        {
            slot.Dispose();
        }

        _shares.Clear();
        _hasher.Dispose();
        _scanLock.Dispose();
        _stop.Dispose();
    }

    private sealed class ShareSlot(IndexedShare share) : IDisposable
    {
        public IndexedShare Share { get; } = share;

        public ShareWatcher? Watcher { get; set; }

        private volatile ShareIndexState _state = ShareIndexState.Scanning;

        public ShareIndexState State
        {
            get => _state;
            set => _state = value;
        }

        public void Dispose() => Watcher?.Dispose();
    }
}
