using PaperlessAgent.Core.Indexing;
using PaperlessAgent.Core.Platform;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Indexing;

public sealed class ShareScannerTests : IDisposable
{
    private readonly ShareFixture _f = new();

    public void Dispose() => _f.Dispose();

    private string Key(string path) => _f.Share.CaseInsensitive ? path.ToUpperInvariant() : path;

    [Fact]
    public void StartScanIndexesAllFilesRecursively()
    {
        _f.Write("/a.pdf");
        _f.Write("/Finance/2024/invoice.pdf", "invoice");
        _f.Write("/Finance/2024/Ünïcödé Rechnung.pdf");

        var result = _f.Scan();

        Assert.Equal(3, result.Created);
        Assert.Equal(3, _f.Database.CountFiles("s-test"));
        var file = _f.Database.GetFile("s-test", Key("/Finance/2024/invoice.pdf"))!;
        Assert.Equal("/Finance/2024/invoice.pdf", file.Path);
        Assert.Equal(7, file.Size);
        Assert.NotNull(file.FileId);
        Assert.Null(file.Sha256);
    }

    [Fact]
    public void RescanWithoutChangesReportsNothing()
    {
        _f.Write("/a.pdf");
        _f.Scan();
        var cursor = _f.Database.CurrentCursor();

        var result = _f.Scan();

        Assert.Equal(0, result.TotalChanges);
        Assert.Equal(1, result.Unchanged);
        Assert.Empty(_f.ChangesSince(cursor));
    }

    [Fact]
    public void DetectsCreate()
    {
        _f.Scan();
        var cursor = _f.Database.CurrentCursor();
        _f.Write("/new.pdf");

        _f.ScanPaths("/new.pdf");

        var change = Assert.Single(_f.ChangesSince(cursor));
        Assert.Equal(ChangeKind.Created, change.Kind);
        Assert.Equal("/new.pdf", change.Item.Path);
    }

    [Fact]
    public void DetectsModifyAndClearsHashes()
    {
        var path = _f.Write("/a.pdf", "one", new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        _f.Scan();
        var file = _f.Database.GetFile("s-test", Key("/a.pdf"))!;
        Assert.True(_f.Database.SetHashes(file, "sha", "qxh"));
        var cursor = _f.Database.CurrentCursor();

        File.WriteAllText(path, "two two");
        _f.ScanPaths("/a.pdf");

        var change = Assert.Single(_f.ChangesSince(cursor));
        Assert.Equal(ChangeKind.Modified, change.Kind);
        Assert.Equal(7, change.Item.Size);
        Assert.Null(change.Item.Sha256);
        Assert.Null(_f.Database.GetFile("s-test", Key("/a.pdf"))!.Sha256);
    }

    [Fact]
    public void DetectsRenameAsMoveAndKeepsHashes()
    {
        var path = _f.Write("/a.pdf", "content");
        _f.Scan();
        Assert.True(_f.Database.SetHashes(_f.Database.GetFile("s-test", Key("/a.pdf"))!, "sha", "qxh"));
        var cursor = _f.Database.CurrentCursor();

        File.Move(path, _f.Native("/b.pdf"));
        _f.ScanPaths("/a.pdf", "/b.pdf");

        var change = Assert.Single(_f.ChangesSince(cursor));
        Assert.Equal(ChangeKind.Moved, change.Kind);
        Assert.Equal("/a.pdf", change.OldPath);
        Assert.Equal("/b.pdf", change.Item.Path);
        Assert.Equal("sha", change.Item.Sha256);
        Assert.Equal("qxh", change.Item.QuickXorHash);
    }

    [Fact]
    public void DetectsMoveIntoOtherFolderEvenIfOnlyTheTargetIsReported()
    {
        var path = _f.Write("/Inbox/a.pdf");
        _f.Scan();
        var cursor = _f.Database.CurrentCursor();

        Directory.CreateDirectory(_f.Native("/Archive"));
        File.Move(path, _f.Native("/Archive/a.pdf"));
        _f.ScanPaths("/Archive/a.pdf", "/Inbox/a.pdf");

        var change = Assert.Single(_f.ChangesSince(cursor));
        Assert.Equal(ChangeKind.Moved, change.Kind);
        Assert.Equal("/Inbox/a.pdf", change.OldPath);
        Assert.Equal("/Archive/a.pdf", change.Item.Path);
    }

    [Fact]
    public void FolderRenameProducesMovedPerFile()
    {
        _f.Write("/Old/a.pdf");
        _f.Write("/Old/sub/b.pdf");
        _f.Write("/Other/c.pdf");
        _f.Scan();
        var cursor = _f.Database.CurrentCursor();

        Directory.Move(_f.Native("/Old"), _f.Native("/New"));
        _f.ScanPaths("/Old", "/New");

        var changes = _f.ChangesSince(cursor);
        Assert.Equal(2, changes.Count);
        Assert.All(changes, c => Assert.Equal(ChangeKind.Moved, c.Kind));
        Assert.Contains(changes, c => c.OldPath == "/Old/a.pdf" && c.Item.Path == "/New/a.pdf");
        Assert.Contains(changes, c => c.OldPath == "/Old/sub/b.pdf" && c.Item.Path == "/New/sub/b.pdf");
    }

    [Fact]
    public void DetectsDelete()
    {
        var path = _f.Write("/a.pdf");
        _f.Scan();
        var fileId = _f.Database.GetFile("s-test", Key("/a.pdf"))!.FileId;
        var cursor = _f.Database.CurrentCursor();

        File.Delete(path);
        _f.ScanPaths("/a.pdf");

        var change = Assert.Single(_f.ChangesSince(cursor));
        Assert.Equal(ChangeKind.Deleted, change.Kind);
        Assert.Equal("/a.pdf", change.Item.Path);
        Assert.Equal(fileId, change.Item.FileId);
        Assert.Equal(0, _f.Database.CountFiles("s-test"));
    }

    [Fact]
    public void FolderDeleteRemovesAllFilesBelow()
    {
        _f.Write("/Gone/a.pdf");
        _f.Write("/Gone/sub/b.pdf");
        _f.Write("/Stay/c.pdf");
        _f.Scan();
        var cursor = _f.Database.CurrentCursor();

        Directory.Delete(_f.Native("/Gone"), recursive: true);
        _f.ScanPaths("/Gone");

        var changes = _f.ChangesSince(cursor);
        Assert.Equal(2, changes.Count);
        Assert.All(changes, c => Assert.Equal(ChangeKind.Deleted, c.Kind));
        Assert.Equal(1, _f.Database.CountFiles("s-test"));
    }

    [Fact]
    public void SafeSaveIsReportedAsModifiedNotDeleteAndCreate()
    {
        var path = _f.Write("/report.docx", "v1", new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        _f.Scan();
        var oldId = _f.Database.GetFile("s-test", Key("/report.docx"))!.FileId;
        var cursor = _f.Database.CurrentCursor();

        // Editor pattern: write a temp file, replace the original with it.
        var temp = _f.Write("/~WRL0001.tmp", "version 2");
        File.Move(temp, path, overwrite: true);
        _f.ScanPaths("/~WRL0001.tmp", "/report.docx");

        var change = Assert.Single(_f.ChangesSince(cursor));
        Assert.Equal(ChangeKind.Modified, change.Kind);
        Assert.Equal("/report.docx", change.Item.Path);
        Assert.NotEqual(oldId, change.Item.FileId);
    }

    [Fact]
    public void FullRescanAfterMissedEventsReconcilesEverything()
    {
        _f.Write("/keep.pdf");
        var del = _f.Write("/delete.pdf");
        var mov = _f.Write("/move.pdf", "move me");
        _f.Scan();
        var cursor = _f.Database.CurrentCursor();

        // Agent was off, or the watcher buffer overflowed.
        File.Delete(del);
        Directory.CreateDirectory(_f.Native("/moved"));
        File.Move(mov, _f.Native("/moved/move.pdf"));
        _f.Write("/added.pdf");

        var result = _f.Scan();

        Assert.Equal(1, result.Created);
        Assert.Equal(1, result.Moved);
        Assert.Equal(1, result.Deleted);
        Assert.Equal(1, result.Unchanged);
        Assert.Equal(3, _f.ChangesSince(cursor).Count);
    }

    [Fact]
    public void ScanOfPathsOutsideTheShareIsIgnored()
    {
        using var other = new TempDirectory();
        var result = _f.Scanner.ScanPaths(_f.Share, [other.Combine("x.pdf"), Path.GetTempPath()]);
        Assert.Equal(0, result.TotalChanges);
    }

    [Fact]
    public void UnavailableRootThrowsAndNeverInfersDeletions()
    {
        _f.Write("/a.pdf");
        _f.Scan();
        var share = new IndexedShare("s-test", Path.Combine(_f.DataDirectory, "unplugged"));

        Assert.Throws<ShareUnavailableException>(() => _f.Scanner.ScanShare(share));
        Assert.Equal(1, _f.Database.CountFiles("s-test"));
    }

    [Fact]
    public void SkipsUploadTempFiles()
    {
        _f.Write("/.paperless-upload-123.tmp");
        _f.Write("/Inbox/.paperless-upload-abc.tmp");
        Assert.Equal(0, _f.Scan().Created);
    }

    [Fact]
    public void SkipsHiddenFilesAndFolders()
    {
        var hidden = _f.Write(OperatingSystem.IsWindows() ? "/hidden.pdf" : "/.hidden.pdf");
        var hiddenDir = _f.Native(OperatingSystem.IsWindows() ? "/HiddenDir" : "/.HiddenDir");
        Directory.CreateDirectory(hiddenDir);
        File.WriteAllText(Path.Combine(hiddenDir, "inside.pdf"), "x");
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(hidden, FileAttributes.Hidden);
            new DirectoryInfo(hiddenDir).Attributes |= FileAttributes.Hidden;
        }

        _f.Write("/visible.pdf");

        Assert.Equal(1, _f.Scan().Created);
        Assert.Equal(0, _f.ScanPaths(Path.GetRelativePath(_f.Root, Path.Combine(hiddenDir, "inside.pdf")).Replace('\\', '/')).Created);
    }

    [Fact]
    public void HiddenFilesAreIndexedWhenConfigured()
    {
        using var f = new ShareFixture(options: new ScanOptions { SkipHiddenAndSystem = false });
        var hidden = f.Write(OperatingSystem.IsWindows() ? "/hidden.pdf" : "/.hidden.pdf");
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(hidden, FileAttributes.Hidden);
        }

        Assert.Equal(1, f.Scan().Created);
    }

    [Fact]
    public void DoesNotFollowSymlinksOutOfTheShare()
    {
        using var outside = new TempDirectory();
        File.WriteAllText(outside.Combine("secret.pdf"), "secret");
        try
        {
            Directory.CreateSymbolicLink(_f.Native("/link"), outside.Path);
            File.CreateSymbolicLink(_f.Native("/filelink.pdf"), outside.Combine("secret.pdf"));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return; // Creating symlinks needs developer mode or admin on Windows.
        }

        _f.Write("/real.pdf");

        Assert.Equal(1, _f.Scan().Created);
        Assert.Null(_f.Database.GetFile("s-test", Key("/link/secret.pdf")));
        Assert.Equal(0, _f.ScanPaths("/link/secret.pdf").Created);
    }

    [WindowsFact]
    public void SkipsCloudPlaceholdersByDefault()
    {
        var offline = _f.Write("/cloud.pdf");
        File.SetAttributes(offline, FileAttributes.Offline);
        _f.Write("/local.pdf");

        Assert.Equal(1, _f.Scan().Created);

        using var f2 = new ShareFixture(options: new ScanOptions { SkipCloudPlaceholders = false });
        var p = f2.Write("/cloud.pdf");
        File.SetAttributes(p, FileAttributes.Offline);
        Assert.Equal(1, f2.Scan().Created);
    }

    [WindowsFact]
    public void CaseOnlyRenameIsAMove()
    {
        var path = _f.Write("/invoice.pdf");
        _f.Scan();
        var cursor = _f.Database.CurrentCursor();

        File.Move(path, _f.Native("/Invoice.PDF"));
        _f.ScanPaths("/Invoice.PDF");

        var change = Assert.Single(_f.ChangesSince(cursor));
        Assert.Equal(ChangeKind.Moved, change.Kind);
        Assert.Equal("/invoice.pdf", change.OldPath);
        Assert.Equal("/Invoice.PDF", change.Item.Path);
    }

    [WindowsFact]
    public void NtfsFileIdsAreStableAcrossRename()
    {
        var path = _f.Write("/a.pdf");
        var id = _f.Identity.GetFileId(path);
        File.Move(path, _f.Native("/b.pdf"));

        Assert.NotNull(id);
        Assert.Matches("^[0-9a-f]{16}:[0-9a-f]{32}$", id);
        Assert.Equal(id, _f.Identity.GetFileId(_f.Native("/b.pdf")));
        Assert.True(_f.Identity.HasStableIds(_f.Root));
    }

    [Fact]
    public void WithoutStableIdsMovesBecomeDeleteAndCreate()
    {
        using var f = new ShareFixture(identity: NullFileIdentityProvider.Instance);
        var path = f.Write("/a.pdf");
        f.Scan();
        var cursor = f.Database.CurrentCursor();

        File.Move(path, f.Native("/b.pdf"));
        f.ScanPaths("/a.pdf", "/b.pdf");

        var changes = f.ChangesSince(cursor);
        Assert.Equal(2, changes.Count);
        Assert.Contains(changes, c => c.Kind == ChangeKind.Created && c.Item.Path == "/b.pdf" && c.Item.FileId == null);
        Assert.Contains(changes, c => c.Kind == ChangeKind.Deleted && c.Item.Path == "/a.pdf");
    }

    [Fact]
    public void ReadOnlyAttributeIsReported()
    {
        var path = _f.Write("/ro.pdf");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            _f.Scan();
            var item = _f.Database.GetFile("s-test", Key("/ro.pdf"))!.ToItem();
            Assert.Contains("readonly", item.Attributes);
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Fact]
    public void ScanningNeverChangesFilesOnDisk()
    {
        var a = _f.Write("/a.pdf", "a", new DateTime(2020, 5, 5, 0, 0, 0, DateTimeKind.Utc));
        var before = (File.ReadAllText(a), File.GetLastWriteTimeUtc(a), File.GetAttributes(a));
        var entriesBefore = Directory.GetFileSystemEntries(_f.Root, "*", SearchOption.AllDirectories);

        _f.Scan();
        _f.ScanPaths("/a.pdf", "/missing.pdf");

        Assert.Equal(before, (File.ReadAllText(a), File.GetLastWriteTimeUtc(a), File.GetAttributes(a)));
        Assert.Equal(entriesBefore, Directory.GetFileSystemEntries(_f.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void StartScanOf20000FilesIsFast()
    {
        for (var d = 0; d < 100; d++)
        {
            var dir = _f.Native($"/d{d:000}");
            Directory.CreateDirectory(dir);
            for (var i = 0; i < 200; i++)
            {
                File.WriteAllBytes(Path.Combine(dir, $"f{i:000}.pdf"), []);
            }
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = _f.Scan();
        watch.Stop();

        Assert.Equal(20_000, result.Created);
        // Acceptance target: 100,000 files < 1 min on SSD; 20,000 must stay well below 12 s even on CI runners.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(12), $"Scan took {watch.Elapsed}");

        watch.Restart();
        Assert.Equal(20_000, _f.Scan().Unchanged);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(12), $"Rescan took {watch.Elapsed}");
    }
}
