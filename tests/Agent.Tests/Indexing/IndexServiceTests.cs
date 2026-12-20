using System.Collections.Concurrent;
using PaperlessAgent.Core.Indexing;
using PaperlessAgent.Core.Platform;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Indexing;

/// <summary>Integration tests with a real FileSystemWatcher.</summary>
public sealed class IndexServiceTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly IndexDatabase _db;
    private readonly IndexService _service;
    private readonly ConcurrentQueue<string> _notifications = new();

    public IndexServiceTests()
    {
        _db = new IndexDatabase(_dir.Combine("index.db"));
        _service = new IndexService(_db, FileIdentityProviders.ForCurrentOs());
        _service.ChangesAvailable += _notifications.Enqueue;
    }

    public void Dispose()
    {
        _service.Dispose();
        _db.Dispose();
        _dir.Dispose();
    }

    private string MakeRoot(string name)
    {
        var root = _dir.Combine(name);
        Directory.CreateDirectory(root);
        return root;
    }

    private static async Task<bool> Eventually(Func<bool> condition, int seconds = 15)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(100);
        }

        return condition();
    }

    [Fact]
    public async Task StartScanThenWatcherPicksUpLiveChanges()
    {
        var root = MakeRoot("docs");
        File.WriteAllText(Path.Combine(root, "existing.pdf"), "x");
        await _service.SetSharesAsync([new IndexedShare("s-1", root)]);
        Assert.Equal(1, _db.CountFiles("s-1"));
        Assert.Equal(ShareIndexState.Ready, _service.States["s-1"]);
        var cursor = _db.CurrentCursor();

        File.WriteAllText(Path.Combine(root, "new.pdf"), "y");
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.Move(Path.Combine(root, "existing.pdf"), Path.Combine(root, "sub", "moved.pdf"));

        Assert.True(await Eventually(() => _db.CountFiles("s-1") == 2
                                           && _db.GetChanges("s-1", cursor, 100).Changes.Any(c => c.Kind == ChangeKind.Moved)));
        var changes = _db.GetChanges("s-1", cursor, 100).Changes;
        Assert.Contains(changes, c => c.Kind == ChangeKind.Created && c.Item.Path == "/new.pdf");
        Assert.Contains(changes, c => c.Kind == ChangeKind.Moved && c.OldPath == "/existing.pdf" && c.Item.Path == "/sub/moved.pdf");
        Assert.Contains("s-1", _notifications);
    }

    [Fact]
    public async Task HashesArriveInTheBackground()
    {
        var root = MakeRoot("docs");
        File.WriteAllText(Path.Combine(root, "a.pdf"), "abc");
        _service.Start();
        await _service.SetSharesAsync([new IndexedShare("s-1", root)]);

        Assert.True(await Eventually(() => _db.CountFilesWithoutHashes() == 0 && _service.PendingHashes == 0));
    }

    [Fact]
    public async Task RemovingAShareStopsServingItAndLeavesDiskUntouched()
    {
        var root = MakeRoot("docs");
        var file = Path.Combine(root, "a.pdf");
        File.WriteAllText(file, "x");
        await _service.SetSharesAsync([new IndexedShare("s-1", root)]);

        await _service.SetSharesAsync([]);

        Assert.Equal(0, _db.CountFiles("s-1"));
        Assert.Null(_service.GetShare("s-1"));
        Assert.True(File.Exists(file));
        Assert.Equal("x", File.ReadAllText(file));
    }

    [Fact]
    public async Task UnavailableShareIsMarkedAndKeepsItsIndex()
    {
        var root = MakeRoot("usb");
        File.WriteAllText(Path.Combine(root, "a.pdf"), "x");
        await _service.SetSharesAsync([new IndexedShare("s-1", root)]);

        var moved = root + "-unplugged";
        Directory.Move(root, moved);
        await _service.ScanAsync("s-1", null);

        Assert.Equal(ShareIndexState.Unavailable, _service.States["s-1"]);
        Assert.Equal(1, _db.CountFiles("s-1"));

        Directory.Move(moved, root);
        await _service.ScanAsync("s-1", null);
        Assert.Equal(ShareIndexState.Ready, _service.States["s-1"]);
    }

    [Fact]
    public async Task IndexOfStaleSharesIsDroppedOnStart()
    {
        _db.EnsureShare("s-old");
        await _service.SetSharesAsync([]);
        Assert.DoesNotContain("s-old", _db.GetShareIds());
    }

    [Fact]
    public async Task ChangingTheRootOfAShareRebuildsIt()
    {
        var a = MakeRoot("a");
        var b = MakeRoot("b");
        File.WriteAllText(Path.Combine(a, "1.pdf"), "x");
        File.WriteAllText(Path.Combine(b, "2.pdf"), "x");
        File.WriteAllText(Path.Combine(b, "3.pdf"), "x");
        await _service.SetSharesAsync([new IndexedShare("s-1", a)]);
        var cursor = _db.CurrentCursor();

        await _service.SetSharesAsync([new IndexedShare("s-1", b)]);

        Assert.Equal(2, _db.CountFiles("s-1"));
        Assert.True(_db.GetChanges("s-1", cursor, 10).Reset);
    }

    [Fact]
    public async Task WatcherOverflowTriggersFullRescan()
    {
        var root = MakeRoot("docs");
        await _service.SetSharesAsync([new IndexedShare("s-1", root)]);
        var batches = new ConcurrentQueue<IReadOnlyCollection<string>?>();
        using var watcher = new ShareWatcher(
            new IndexedShare("s-1", root),
            batch =>
            {
                batches.Enqueue(batch);
                return Task.CompletedTask;
            },
            quiet: TimeSpan.FromMilliseconds(50));

        watcher.Touch(Path.Combine(root, "a"));
        watcher.RequestRescan();

        Assert.True(await Eventually(() => !batches.IsEmpty));
        Assert.True(batches.TryDequeue(out var batch));
        Assert.Null(batch);
    }

    [Fact]
    public async Task WatcherDebouncesBursts()
    {
        var root = MakeRoot("docs");
        var batches = new ConcurrentQueue<IReadOnlyCollection<string>?>();
        using var watcher = new ShareWatcher(
            new IndexedShare("s-1", root),
            batch =>
            {
                batches.Enqueue(batch);
                return Task.CompletedTask;
            },
            quiet: TimeSpan.FromMilliseconds(200));

        for (var i = 0; i < 50; i++)
        {
            watcher.Touch(Path.Combine(root, $"f{i}"));
        }

        Assert.True(await Eventually(() => !batches.IsEmpty));
        await Task.Delay(400);
        var batch = Assert.Single(batches);
        Assert.Equal(50, batch!.Count);
    }
}
