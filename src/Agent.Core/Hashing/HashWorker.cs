using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PaperlessAgent.Core.Indexing;
using PaperlessAgent.Core.Paths;
using PaperlessAgent.Core.Platform;

namespace PaperlessAgent.Core.Hashing;

/// <summary>
/// Background hashing: computes SHA-256 and QuickXorHash for indexed files without hashes on
/// one low-priority thread (Windows background mode lowers CPU and I/O priority). Files are
/// opened read-only with full sharing. A file whose size or mtime changes during hashing is
/// left for the next round. Paused while the agent is paused or battery saver is on.
/// </summary>
public sealed class HashWorker : IDisposable
{
    private readonly IndexDatabase _index;
    private readonly Func<string, string?> _resolveRoot;
    private readonly IPowerStatus _power;
    private readonly ILogger _logger;
    private readonly TimeSpan _retryFailedAfter;
    private readonly TimeProvider _time;
    private readonly AutoResetEvent _wake = new(false);
    private readonly ConcurrentDictionary<string, IReadOnlyList<PathPattern>> _exclusions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Share, string Key), DateTimeOffset> _failed = new();
    private readonly CancellationTokenSource _stop = new();
    private Thread? _thread;
    private volatile bool _paused;
    private int _pending;

    /// <summary>Creates the worker; <paramref name="resolveRoot"/> maps a share id to its root (null if gone).</summary>
    public HashWorker(
        IndexDatabase index,
        Func<string, string?> resolveRoot,
        IPowerStatus? power = null,
        ILogger<HashWorker>? logger = null,
        TimeSpan? retryFailedAfter = null,
        TimeProvider? time = null)
    {
        _index = index;
        _resolveRoot = resolveRoot;
        _power = power ?? PowerStatus.ForCurrentOs();
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _retryFailedAfter = retryFailedAfter ?? TimeSpan.FromMinutes(30);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Raised (on the worker thread) when hashes of a share were stored.</summary>
    public event Action<string>? HashesStored;

    /// <summary>Files still waiting for hashes (approximate, updated per round).</summary>
    public int Pending => Volatile.Read(ref _pending);

    public bool Paused
    {
        get => _paused;
        set
        {
            _paused = value;
            if (!value)
            {
                Wake();
            }
        }
    }

    /// <summary>Server hints: files matching these patterns are not hashed.</summary>
    public void SetExclusions(string shareId, IEnumerable<string> patterns)
    {
        _exclusions[shareId] = patterns.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => new PathPattern(p)).ToList();
        Wake();
    }

    public void Start()
    {
        if (_thread is not null)
        {
            return;
        }

        _thread = new Thread(Run) { IsBackground = true, Name = "paperless-agent-hashing" };
        _thread.Start();
    }

    /// <summary>Signals that new files may need hashing.</summary>
    public void Wake() => _wake.Set();

    /// <summary>Hashes everything that is pending right now on the calling thread (tests, diagnostics).</summary>
    public int RunOnce(CancellationToken cancellationToken = default)
    {
        var total = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            var done = ProcessBatch(cancellationToken);
            if (done == 0)
            {
                break;
            }

            total += done;
        }

        return total;
    }

    private void Run()
    {
        BackgroundPriority.Enter();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var processed = 0;
                if (!_paused && !_power.BatterySaverOn)
                {
                    try
                    {
                        processed = ProcessBatch(_stop.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
#pragma warning disable CA1031 // The worker must survive unexpected errors; they are logged.
                    catch (Exception ex)
#pragma warning restore CA1031
                    {
                        Log.HashingRoundFailed(_logger, ex);
                    }
                }

                if (processed == 0)
                {
                    WaitHandle.WaitAny([_wake, _stop.Token.WaitHandle], TimeSpan.FromMinutes(1));
                }
            }
        }
        finally
        {
            BackgroundPriority.Leave();
        }
    }

    /// <summary>Returns the number of files that were hashed.</summary>
    private int ProcessBatch(CancellationToken cancellationToken)
    {
        var candidates = _index.GetFilesWithoutHashes(500);
        Volatile.Write(ref _pending, _index.CountFilesWithoutHashes());
        var now = _time.GetUtcNow();
        var hashed = 0;
        var stored = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_paused || _power.BatterySaverOn)
            {
                break;
            }

            if (_failed.TryGetValue((file.ShareId, file.Key), out var failedAt) && now - failedAt < _retryFailedAfter)
            {
                continue;
            }

            if (_exclusions.TryGetValue(file.ShareId, out var patterns) && PathPattern.AnyMatch(patterns, file.Path))
            {
                continue;
            }

            if (TryHash(file, cancellationToken))
            {
                hashed++;
                stored.Add(file.ShareId);
            }
        }

        foreach (var share in stored)
        {
            HashesStored?.Invoke(share);
        }

        Volatile.Write(ref _pending, _index.CountFilesWithoutHashes());
        return hashed;
    }

    private bool TryHash(IndexedFile file, CancellationToken cancellationToken)
    {
        var root = _resolveRoot(file.ShareId);
        if (root is null || SharePath.TryResolve(root, file.Path, out var native) != PathRejection.None)
        {
            return false;
        }

        try
        {
            var before = new FileInfo(native);
            if (!before.Exists || before.Length != file.Size || before.LastWriteTimeUtc.Ticks != file.ModifiedTicks)
            {
                // Changed since indexing; the watcher/scanner will update the entry first.
                return false;
            }

            var hashes = ContentHasher.HashFile(native, cancellationToken);
            var after = new FileInfo(native);
            if (!after.Exists || after.Length != file.Size || after.LastWriteTimeUtc.Ticks != file.ModifiedTicks
                || hashes.Size != file.Size)
            {
                return false;
            }

            _failed.TryRemove((file.ShareId, file.Key), out _);
            return _index.SetHashes(file, hashes.Sha256, hashes.QuickXorHash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _failed[(file.ShareId, file.Key)] = _time.GetUtcNow();
            Log.CannotHash(_logger, file.Path, file.ShareId, ex.Message);
            return false;
        }
    }

    private int _disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _stop.Cancel();
        _wake.Set();
        _thread?.Join(TimeSpan.FromSeconds(5));
        _stop.Dispose();
        _wake.Dispose();
    }
}
