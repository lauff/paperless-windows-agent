using PaperlessAgent.Core.Hashing;
using PaperlessAgent.Core.Platform;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Hashing;

public sealed class HashWorkerTests : IDisposable
{
    private readonly ShareFixture _f = new();
    private readonly FakePower _power = new();
    private readonly HashWorker _worker;

    public HashWorkerTests()
    {
        _worker = new HashWorker(_f.Database, id => id == _f.Share.ShareId ? _f.Root : null, _power);
    }

    public void Dispose()
    {
        _worker.Dispose();
        _f.Dispose();
    }

    private string Key(string p) => _f.Share.CaseInsensitive ? p.ToUpperInvariant() : p;

    [Fact]
    public void HashesPendingFilesAndJournalsModified()
    {
        _f.Write("/a.pdf", "The quick brown fox jumps over the lazy dog");
        _f.Write("/b.pdf", "");
        _f.Scan();
        var cursor = _f.Database.CurrentCursor();
        var stored = new List<string>();
        _worker.HashesStored += stored.Add;

        Assert.Equal(2, _worker.RunOnce());

        var a = _f.Database.GetFile("s-test", Key("/a.pdf"))!;
        Assert.Equal("d7a8fbb307d7809469ca9abcb0082e4f8d5651e46d3cdb762d02d0bf37c9e592", a.Sha256);
        Assert.Equal("bMSlbysmxJL6S75XwfMcQZOpcr4=", a.QuickXorHash);
        Assert.Equal(Convert.ToBase64String(new byte[20]), _f.Database.GetFile("s-test", Key("/b.pdf"))!.QuickXorHash);

        var changes = _f.ChangesSince(cursor);
        Assert.Equal(2, changes.Count);
        Assert.All(changes, c => Assert.Equal(ChangeKind.Modified, c.Kind));
        Assert.All(changes, c => Assert.NotNull(c.Item.Sha256));
        Assert.Equal(["s-test"], stored);
        Assert.Equal(0, _worker.Pending);
        Assert.Equal(0, _worker.RunOnce());
    }

    [Fact]
    public void UnchangedFilesAreNotRehashed()
    {
        _f.Write("/a.pdf", "x");
        _f.Scan();
        _worker.RunOnce();
        _f.Scan();

        Assert.Equal(0, _worker.RunOnce());
    }

    [Fact]
    public void ModifiedFileIsRehashedAfterRescan()
    {
        var path = _f.Write("/a.pdf", "one", new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        _f.Scan();
        _worker.RunOnce();
        var first = _f.Database.GetFile("s-test", Key("/a.pdf"))!.Sha256;

        File.WriteAllText(path, "two");
        _f.ScanPaths("/a.pdf");
        Assert.Equal(1, _worker.RunOnce());

        Assert.NotEqual(first, _f.Database.GetFile("s-test", Key("/a.pdf"))!.Sha256);
    }

    [Fact]
    public void FileChangedSinceIndexingIsSkipped()
    {
        var path = _f.Write("/a.pdf", "one", new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        _f.Scan();
        File.WriteAllText(path, "changed content");

        Assert.Equal(0, _worker.RunOnce());
        Assert.Null(_f.Database.GetFile("s-test", Key("/a.pdf"))!.Sha256);
    }

    [Fact]
    public void DeletedFileIsSkipped()
    {
        var path = _f.Write("/a.pdf");
        _f.Scan();
        File.Delete(path);

        Assert.Equal(0, _worker.RunOnce());
    }

    [Fact]
    public void ExcludedByHintsIsNotHashed()
    {
        _f.Write("/Videos/clip.mp4");
        _f.Write("/Docs/a.pdf");
        _f.Scan();
        _worker.SetExclusions("s-test", ["**/*.mp4", ""]);

        Assert.Equal(1, _worker.RunOnce());
        Assert.Null(_f.Database.GetFile("s-test", Key("/Videos/clip.mp4"))!.Sha256);
    }

    [Fact]
    public void PausedOrBatterySaverDefersHashing()
    {
        _f.Write("/a.pdf");
        _f.Scan();

        _worker.Paused = true;
        Assert.Equal(0, _worker.RunOnce());
        _worker.Paused = false;
        _power.BatterySaverOn = true;
        Assert.Equal(0, _worker.RunOnce());
        _power.BatterySaverOn = false;
        Assert.Equal(1, _worker.RunOnce());
    }

    [Fact]
    public void BackgroundThreadHashesNewFiles()
    {
        _f.Write("/a.pdf", "abc");
        _f.Scan();
        using var done = new ManualResetEventSlim();
        _worker.HashesStored += _ => done.Set();

        _worker.Start();
        _worker.Wake();

        Assert.True(done.Wait(TimeSpan.FromSeconds(10)));
        Assert.NotNull(_f.Database.GetFile("s-test", Key("/a.pdf"))!.Sha256);
    }

    [Fact]
    public void HashingDoesNotModifyTheFile()
    {
        var path = _f.Write("/a.pdf", "content", new DateTime(2021, 3, 3, 0, 0, 0, DateTimeKind.Utc));
        var before = (File.GetLastWriteTimeUtc(path), File.GetAttributes(path), new FileInfo(path).Length);
        _f.Scan();
        _worker.RunOnce();

        Assert.Equal(before, (File.GetLastWriteTimeUtc(path), File.GetAttributes(path), new FileInfo(path).Length));
    }

    private sealed class FakePower : IPowerStatus
    {
        public bool BatterySaverOn { get; set; }
    }
}
