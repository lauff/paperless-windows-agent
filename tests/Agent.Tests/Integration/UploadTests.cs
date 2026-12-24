using System.Text.Json;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.Core.Handlers;
using PaperlessAgent.Core.Hashing;
using PaperlessAgent.Core.Indexing;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.MockServer;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Integration;

/// <summary><c>upload</c> against the mock server: always a new file.</summary>
public sealed class UploadTests
{
    private static byte[] RandomBytes(int length, int seed = 1)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>Engine with one enabled share that allows uploads; the share root is the target.</summary>
    private static async Task<(EngineFixture Fixture, MockAgentConnection Connection, string Target)> StartAsync(
        IDiskSpace? disk = null,
        UploadOptions? uploads = null)
    {
        var f = await EngineFixture.StartAsync(configureEngine: o => o with { DiskSpace = disk ?? new FixedDiskSpace(long.MaxValue / 4), Uploads = uploads });
        await f.Engine.SetModeAsync(f.ShareId, ShareMode.UploadOnly);
        var connection = await f.ConnectedAsync();
        return (f, connection, f.ShareRoot);
    }

    private static string[] AllEntries(string folder) =>
        Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(folder, p).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static async Task WaitForNoTempFilesAsync(string folder) =>
        await EngineFixture.WaitUntilAsync(
            () => !Directory.EnumerateFiles(folder, FileFilter.UploadTempPrefix + "*", SearchOption.AllDirectories).Any(),
            because: "temp file was not removed");

    [Fact]
    public async Task UploadCreatesNewFileInSubfolderAndReportsItem()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;
        var data = RandomBytes(700_000);

        var outcome = await c.UploadAsync(f.ShareId, "/2024", "Scan 2024-12-20.pdf", data);

        Assert.Null(outcome.Error);
        Assert.NotNull(outcome.Ready);
        Assert.Equal("/2024/Scan 2024-12-20.pdf", outcome.Result!.Path);
        var native = Path.Combine(target, "2024", "Scan 2024-12-20.pdf");
        Assert.Equal(data, await File.ReadAllBytesAsync(native));
        var item = outcome.Result.Item;
        Assert.Equal(outcome.Result.Path, item.Path);
        Assert.Equal(data.Length, item.Size);
        Assert.Equal(MockAgentConnection.Sha256Hex(data), item.Sha256);
        Assert.Equal(QuickXorHash.HashBase64(data), item.QuickXorHash);
        Assert.NotNull(item.FileId);
        Assert.Equal(["2024", "2024/Scan 2024-12-20.pdf"], AllEntries(target));
        Assert.Equal(data.Length, outcome.CreditGranted);
        Assert.False((File.GetAttributes(native) & FileAttributes.Hidden) != 0);
    }

    [Fact]
    public async Task LargeUploadStaysWithinCredit()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;
        var data = RandomBytes((3 * 1024 * 1024) + 123, seed: 2);

        var outcome = await c.UploadAsync(f.ShareId, "/", "big.pdf", data, new UploadBehavior { ChunkSize = ProtocolLimits.MaxChunkPayload });

        Assert.Null(outcome.Error);
        Assert.Equal("/big.pdf", outcome.Result!.Path);
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(target, "big.pdf")));
        Assert.True(outcome.CreditGranted >= data.Length - ProtocolLimits.InitialCredit);
    }

    [Fact]
    public async Task EmptyFileCanBeUploaded()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;

        var outcome = await c.UploadAsync(f.ShareId, "/", "empty.txt", []);

        Assert.Null(outcome.Error);
        Assert.Equal(0, new FileInfo(Path.Combine(target, "empty.txt")).Length);
    }

    [Fact]
    public async Task ExistingFilesAreNeverOverwritten()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;
        var original = Path.Combine(target, "Scan.pdf");
        var second = Path.Combine(target, "Scan (PPL-1).pdf");
        await File.WriteAllTextAsync(original, "original");
        await File.WriteAllTextAsync(second, "second");
        var past = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(original, past);
        File.SetLastWriteTimeUtc(second, past);

        var first = await c.UploadAsync(f.ShareId, "/", "Scan.pdf", RandomBytes(10, 3));
        var third = await c.UploadAsync(f.ShareId, "/", "Scan.pdf", RandomBytes(11, 4));

        Assert.Equal("/Scan (PPL-2).pdf", first.Result!.Path);
        Assert.Equal("/Scan (PPL-3).pdf", third.Result!.Path);
        Assert.Equal("original", await File.ReadAllTextAsync(original));
        Assert.Equal("second", await File.ReadAllTextAsync(second));
        Assert.Equal(past, File.GetLastWriteTimeUtc(original));
        Assert.Equal(past, File.GetLastWriteTimeUtc(second));
    }

    [Fact]
    public async Task FolderWithTheSameNameIsNotReplaced()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;
        Directory.CreateDirectory(Path.Combine(target, "report"));

        var outcome = await c.UploadAsync(f.ShareId, "/", "report", RandomBytes(5));

        Assert.Equal("/report (PPL-1)", outcome.Result!.Path);
        Assert.True(Directory.Exists(Path.Combine(target, "report")));
    }

    [Fact]
    public async Task HashMismatchRemovesEverything()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;

        var outcome = await c.UploadAsync(f.ShareId, "/new/deeper", "x.pdf", RandomBytes(5000), new UploadBehavior { AnnouncedSha256 = new string('0', 64) });

        Assert.Equal(ErrorCode.HashMismatch, outcome.Error!.Code);
        Assert.Empty(AllEntries(target));
    }

    [Fact]
    public async Task ExistingFoldersAreKeptAfterAFailure()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;
        Directory.CreateDirectory(Path.Combine(target, "2024"));

        var outcome = await c.UploadAsync(f.ShareId, "/2024/new", "x.pdf", RandomBytes(10), new UploadBehavior { AnnouncedSha256 = new string('1', 64) });

        Assert.Equal(ErrorCode.HashMismatch, outcome.Error!.Code);
        Assert.Equal(["2024"], AllEntries(target));
    }

    [Fact]
    public async Task FewerBytesThanAnnouncedIsAMismatch()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;
        var data = RandomBytes(1000);

        var outcome = await c.UploadAsync(f.ShareId, "/", "short.pdf", data, new UploadBehavior { AnnouncedSize = 2000 });

        Assert.Equal(ErrorCode.HashMismatch, outcome.Error!.Code);
        Assert.Empty(AllEntries(target));
    }

    [Fact]
    public async Task MoreBytesThanAnnouncedIsRefused()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;

        var outcome = await c.UploadAsync(f.ShareId, "/", "long.pdf", RandomBytes(1000), new UploadBehavior { AnnouncedSize = 10, ChunkSize = 100 });

        Assert.Equal(ErrorCode.InvalidRequest, outcome.Error!.Code);
        await WaitForNoTempFilesAsync(target);
        Assert.Empty(AllEntries(target));
    }

    [Fact]
    public async Task StreamEndCanNameTheStreamId()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;

        var outcome = await c.UploadAsync(f.ShareId, "/", "by-id.pdf", RandomBytes(100), new UploadBehavior { EndByStreamId = true });

        Assert.Null(outcome.Error);
        Assert.True(File.Exists(Path.Combine(target, "by-id.pdf")));
    }

    [Fact]
    public async Task ShareWithoutUploadPermissionIsNotAllowed()
    {
        await using var f = await EngineFixture.StartAsync();
        var c = await f.ConnectedAsync();

        var outcome = await c.UploadAsync(f.ShareId, "/", "x.pdf", RandomBytes(10));

        Assert.Equal(ErrorCode.UploadNotAllowed, outcome.Error!.Code);
        Assert.Null(outcome.Ready);
        Assert.Empty(Directory.GetFileSystemEntries(f.ShareRoot, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task UploadsCanBeWithdrawn()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;
        await f.Engine.SetModeAsync(f.ShareId, ShareMode.ReadOnly);

        var outcome = await c.UploadAsync(f.ShareId, "/", "x.pdf", RandomBytes(10));

        Assert.Equal(ErrorCode.UploadNotAllowed, outcome.Error!.Code);
        Assert.Empty(AllEntries(target));
    }

    [Fact]
    public async Task UnknownShareIsRefused()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;

        var outcome = await c.UploadAsync("s-unknown", "/", "x.pdf", RandomBytes(10));

        Assert.Equal(ErrorCode.ShareUnknown, outcome.Error!.Code);
        Assert.Empty(AllEntries(target));
    }

    [Fact]
    public async Task ShareNotEnabledInPaperlessIsRefused()
    {
        await using var f = await EngineFixture.StartAsync(configureServer: o => o.DefaultShareState = ShareState.Pending);
        await f.Engine.SetModeAsync(f.ShareId, ShareMode.UploadOnly);
        var c = await f.ConnectedAsync();

        var outcome = await c.UploadAsync(f.ShareId, "/", "x.pdf", RandomBytes(10));

        Assert.Equal(ErrorCode.ShareUnknown, outcome.Error!.Code);
        Assert.Empty(Directory.GetFileSystemEntries(f.ShareRoot));
    }

    [Fact]
    public async Task MissingTargetFolderIsNotAllowed()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;
        Directory.Delete(target);

        var outcome = await c.UploadAsync(f.ShareId, "/", "x.pdf", RandomBytes(10));

        Assert.Equal(ErrorCode.UploadNotAllowed, outcome.Error!.Code);
        Assert.False(Directory.Exists(target));
    }

    [Theory]
    [InlineData("/..", "x.pdf", ErrorCode.OutsideShare)]
    [InlineData("/a/../../x", "x.pdf", ErrorCode.OutsideShare)]
    [InlineData("/a:stream", "x.pdf", ErrorCode.OutsideShare)]
    [InlineData("/CON", "x.pdf", ErrorCode.OutsideShare)]
    [InlineData("/", "CON", ErrorCode.OutsideShare)]
    [InlineData("/", "x.pdf:ads", ErrorCode.OutsideShare)]
    [InlineData("/", "trailing.", ErrorCode.OutsideShare)]
    [InlineData("/", "..", ErrorCode.OutsideShare)]
    [InlineData("/", "a/b.pdf", ErrorCode.InvalidRequest)]
    [InlineData("/", "a\\b.pdf", ErrorCode.InvalidRequest)]
    [InlineData("/", "", ErrorCode.InvalidRequest)]
    [InlineData("/", ".paperless-upload-x.tmp", ErrorCode.InvalidRequest)]
    [InlineData("relative", "x.pdf", ErrorCode.InvalidRequest)]
    public async Task UnsafeFoldersAndNamesAreRefused(string folder, string name, string expected)
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;

        var outcome = await c.UploadAsync(f.ShareId, folder, name, RandomBytes(10));

        Assert.Equal(expected, outcome.Error!.Code);
        Assert.Null(outcome.Ready);
        Assert.Empty(AllEntries(target));
        Assert.Empty(Directory.GetFileSystemEntries(Path.GetDirectoryName(target)!, "x.pdf", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task FileInPlaceOfFolderIsRefused()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;
        await File.WriteAllTextAsync(Path.Combine(target, "2024"), "a file");

        var outcome = await c.UploadAsync(f.ShareId, "/2024", "x.pdf", RandomBytes(10));

        Assert.Equal(ErrorCode.OutsideShare, outcome.Error!.Code);
        Assert.Equal("a file", await File.ReadAllTextAsync(Path.Combine(target, "2024")));
    }

    [Fact]
    public async Task LinkThatLeavesTheTargetIsRefused()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;
        var outside = Path.Combine(f.DataDirectory, "outside");
        Directory.CreateDirectory(outside);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(target, "link"), outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // creating links needs a privilege on Windows without developer mode
        }

        var outcome = await c.UploadAsync(f.ShareId, "/link", "x.pdf", RandomBytes(10));

        Assert.Equal(ErrorCode.OutsideShare, outcome.Error!.Code);
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [Fact]
    public async Task LowDiskSpaceIsRefusedBeforeWriting()
    {
        var (f, c, target) = await StartAsync(disk: new FixedDiskSpace(100 * 1024 * 1024));
        await using var _ = f;

        var outcome = await c.UploadAsync(f.ShareId, "/2024", "x.pdf", RandomBytes(40 * 1024 * 1024));

        Assert.Equal(ErrorCode.NoSpace, outcome.Error!.Code);
        Assert.NotNull(outcome.Error.RetryAfter);
        Assert.Empty(AllEntries(target));
    }

    [Fact]
    public async Task CancelRemovesTheTempFile()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;

        var outcome = await c.UploadAsync(f.ShareId, "/in", "x.pdf", RandomBytes(500_000), new UploadBehavior { CancelAfterBytes = 128 * 1024 });

        Assert.Null(outcome.Result);
        await EngineFixture.WaitUntilAsync(() => AllEntries(target).Length == 0, because: "cancelled upload left files behind");
    }

    [Fact]
    public async Task ConnectionLossRemovesTheTempFile()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;

        await c.UploadAsync(f.ShareId, "/", "x.pdf", RandomBytes(500_000), new UploadBehavior { AbortAfterBytes = 128 * 1024 });

        await EngineFixture.WaitUntilAsync(() => AllEntries(target).Length == 0, because: "aborted upload left files behind");
    }

    [Fact]
    public async Task StalledUploadTimesOut()
    {
        var (f, c, target) = await StartAsync(uploads: new UploadOptions { IdleTimeout = TimeSpan.FromMilliseconds(500) });
        await using var _ = f;

        var outcome = await c.UploadAsync(f.ShareId, "/", "x.pdf", RandomBytes(100_000), new UploadBehavior { StallAfterBytes = 64 * 1024 });

        Assert.Equal(ErrorCode.InvalidRequest, outcome.Error!.Code);
        await WaitForNoTempFilesAsync(target);
        Assert.Empty(AllEntries(target));
    }

    [Fact]
    public async Task SequenceGapAbortsTheUpload()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;

        var outcome = await c.UploadAsync(f.ShareId, "/", "x.pdf", RandomBytes(300_000), new UploadBehavior { SkipSequence = 1 });

        Assert.Equal(ErrorCode.InvalidRequest, outcome.Error!.Code);
        await WaitForNoTempFilesAsync(target);
    }

    [Fact]
    public async Task ParallelUploadsAreLimited()
    {
        var (f, c, target) = await StartAsync(uploads: new UploadOptions { MaxParallelUploads = 1 });
        await using var _ = f;
        UploadOutcome? second = null;

        var first = await c.UploadAsync(f.ShareId, "/", "a.pdf", RandomBytes(1000), new UploadBehavior
        {
            AfterReady = async () => second = await c.UploadAsync(f.ShareId, "/", "b.pdf", RandomBytes(1000)),
        });

        Assert.Null(first.Error);
        Assert.Equal(ErrorCode.Busy, second!.Error!.Code);
        Assert.Equal(["a.pdf"], AllEntries(target));
    }

    [Fact]
    public async Task StaleTempFilesOfCrashedUploadsAreRemoved()
    {
        var (f, c, target) = await StartAsync();
        await using var _ = f;
        var stale = Path.Combine(target, FileFilter.UploadTempPrefix + "old.tmp");
        var recent = Path.Combine(target, FileFilter.UploadTempPrefix + "recent.tmp");
        var unrelated = Path.Combine(target, "keep.tmp");
        foreach (var path in new[] { stale, recent, unrelated })
        {
            await File.WriteAllTextAsync(path, "x");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        }

        File.SetLastWriteTimeUtc(recent, DateTime.UtcNow);

        var outcome = await c.UploadAsync(f.ShareId, "/", "x.pdf", RandomBytes(10));

        Assert.Null(outcome.Error);
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public async Task UploadIsIndexedWithoutTheTempFile()
    {
        var (f, c, _) = await StartAsync();
        await using var __ = f;
        var cursor = (await c.ListAsync(f.ShareId)).Body.Deserialize(ProtocolJsonContext.Default.ListResultBody)!.Cursor;

        var outcome = await c.UploadAsync(f.ShareId, "/Inbox", "scan.pdf", RandomBytes(300_000));
        Assert.Null(outcome.Error);
        Assert.Equal("/Inbox/scan.pdf", outcome.Result!.Path);

        var seen = new List<Change>();
        var until = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < until && !seen.Any(ch => ch.Item.Path == "/Inbox/scan.pdf"))
        {
            var page = (await c.ChangesAsync(f.ShareId, cursor)).Body.Deserialize(ProtocolJsonContext.Default.ChangesResultBody)!;
            seen.AddRange(page.Changes);
            cursor = page.Cursor;
            await Task.Delay(100);
        }

        Assert.Contains(seen, ch => ch.Kind == ChangeKind.Created && ch.Item.Path == "/Inbox/scan.pdf");
        Assert.DoesNotContain(seen, ch => ch.Item.Path.Contains(FileFilter.UploadTempPrefix, StringComparison.Ordinal)
            || (ch.OldPath ?? string.Empty).Contains(FileFilter.UploadTempPrefix, StringComparison.Ordinal));
    }

    private sealed class FixedDiskSpace(long available) : IDiskSpace
    {
        public long? GetAvailableBytes(string folder) => available;
    }
}
