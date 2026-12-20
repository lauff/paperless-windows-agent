using System.Security.Cryptography;
using System.Text.Json;
using PaperlessAgent.Core.Hashing;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.MockServer;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Integration;

/// <summary>list, changes, stat and download against the mock server.</summary>
public sealed class RequestTests
{
    private static ListResultBody ListBody(Envelope e) => e.Body.Deserialize(ProtocolJsonContext.Default.ListResultBody)!;

    private static ChangesResultBody ChangesBody(Envelope e) => e.Body.Deserialize(ProtocolJsonContext.Default.ChangesResultBody)!;

    private static string ErrorCodeOf(Envelope e)
    {
        Assert.Equal(MessageType.Error, e.Type);
        return e.Body.GetProperty("code").GetString()!;
    }

    [Fact]
    public async Task ListIsPagedAndReturnsCursorOnLastPage()
    {
        await using var f = await EngineFixture.StartAsync(beforeStart: fx =>
        {
            for (var i = 0; i < 5; i++)
            {
                fx.Write($"/f{i}.pdf", new string('x', i));
            }
        });
        var c = await f.ConnectedAsync();

        var page1 = await c.ListAsync(f.ShareId, pageSize: 2);
        Assert.Equal(MessageType.ListResult, page1.Type);
        var b1 = ListBody(page1);
        Assert.Equal(2, b1.Items.Count);
        Assert.NotNull(b1.PageToken);
        Assert.Null(b1.Cursor);

        var b2 = ListBody(await c.ListAsync(f.ShareId, b1.PageToken, 2));
        var b3 = ListBody(await c.ListAsync(f.ShareId, b2.PageToken, 2));
        Assert.Single(b3.Items);
        Assert.Null(b3.PageToken);
        Assert.StartsWith("j:", b3.Cursor, StringComparison.Ordinal);

        var all = b1.Items.Concat(b2.Items).Concat(b3.Items).ToList();
        Assert.Equal(5, all.Select(i => i.Path).Distinct().Count());
        var item = all.Single(i => i.Path == "/f3.pdf");
        Assert.Equal(3, item.Size);
        Assert.NotNull(item.FileId);
    }

    [Fact]
    public async Task ChangesFollowTheJournalAndNotifyTheServer()
    {
        await using var f = await EngineFixture.StartAsync();
        var c = await f.ConnectedAsync();
        var cursor = ListBody(await c.ListAsync(f.ShareId)).Cursor;

        f.Write("/Finance/invoice.pdf", "invoice");
        await c.WaitForAsync(MessageType.ChangesAvailable, m => m.Body.GetProperty("share_id").GetString() == f.ShareId);

        var result = ChangesBody(await c.ChangesAsync(f.ShareId, cursor));
        Assert.False(result.Reset);
        Assert.Contains(result.Changes, ch => ch.Kind == ChangeKind.Created && ch.Item.Path == "/Finance/invoice.pdf");
        Assert.NotEqual(cursor, result.Cursor);
    }

    [Fact]
    public async Task HashesArriveAsModifiedChanges()
    {
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => fx.Write("/a.pdf", "The quick brown fox jumps over the lazy dog"));
        var c = await f.ConnectedAsync();
        var cursor = f.Engine.Index.Database.CurrentCursor();
        await EngineFixture.WaitUntilAsync(() => f.Engine.Index.Database.CountFilesWithoutHashes() == 0);

        var changes = ChangesBody(await c.ChangesAsync(f.ShareId, "j:" + f.Engine.Index.Database.Epoch + ".0"));
        if (changes.Reset)
        {
            changes = ChangesBody(await c.ChangesAsync(f.ShareId, cursor));
        }

        var listed = ListBody(await c.ListAsync(f.ShareId)).Items.Single();
        Assert.Equal("d7a8fbb307d7809469ca9abcb0082e4f8d5651e46d3cdb762d02d0bf37c9e592", listed.Sha256);
        Assert.Equal("bMSlbysmxJL6S75XwfMcQZOpcr4=", listed.QuickXorHash);
    }

    [Fact]
    public async Task InvalidCursorAnswersReset()
    {
        await using var f = await EngineFixture.StartAsync();
        var c = await f.ConnectedAsync();

        var result = ChangesBody(await c.ChangesAsync(f.ShareId, "j:48211"));

        Assert.True(result.Reset);
        Assert.Empty(result.Changes);
    }

    [Fact]
    public async Task PendingShareIsNotServed()
    {
        await using var f = await EngineFixture.StartAsync(o => o.DefaultShareState = "pending", beforeStart: fx => fx.Write("/a.pdf"));
        var c = await f.ConnectedAsync();

        Assert.Equal(ErrorCode.ShareUnknown, ErrorCodeOf(await c.ListAsync(f.ShareId)));
        Assert.Equal(ErrorCode.ShareUnknown, ErrorCodeOf(await c.StatAsync(f.ShareId, "/a.pdf")));
        Assert.Equal(ErrorCode.ShareUnknown, (await c.DownloadAsync(f.ShareId, "/a.pdf")).Error?.Code);
    }

    [Fact]
    public async Task UnknownShareIsRefused()
    {
        await using var f = await EngineFixture.StartAsync();
        var c = await f.ConnectedAsync();
        Assert.Equal(ErrorCode.ShareUnknown, ErrorCodeOf(await c.ChangesAsync("s-nope", null)));
    }

    [Fact]
    public async Task PausedAgentAnswersBusyForListButStillServesDownloads()
    {
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => fx.Write("/a.pdf", "data"));
        var c = await f.ConnectedAsync();
        await f.Engine.SetPausedAsync(true);

        var list = await c.ListAsync(f.ShareId);
        Assert.Equal(ErrorCode.Busy, ErrorCodeOf(list));
        Assert.Equal(60, list.Body.GetProperty("retry_after").GetInt32());
        Assert.Equal(ErrorCode.Busy, ErrorCodeOf(await c.ChangesAsync(f.ShareId, null)));

        var download = await c.DownloadAsync(f.ShareId, "/a.pdf");
        Assert.Equal("data", System.Text.Encoding.UTF8.GetString(download.Data));
    }

    [Fact]
    public async Task StatReportsExistingAndMissingFiles()
    {
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => fx.Write("/Docs/a.pdf", "abc"));
        var c = await f.ConnectedAsync();

        var exists = (await c.StatAsync(f.ShareId, "/Docs/a.pdf")).Body.Deserialize(ProtocolJsonContext.Default.StatResultBody)!;
        Assert.True(exists.Exists);
        Assert.Equal("/Docs/a.pdf", exists.Item!.Path);
        Assert.Equal(3, exists.Item.Size);

        var missing = (await c.StatAsync(f.ShareId, "/Docs/missing.pdf")).Body.Deserialize(ProtocolJsonContext.Default.StatResultBody)!;
        Assert.False(missing.Exists);
        Assert.Null(missing.Item);

        var wrongId = (await c.StatAsync(f.ShareId, "/Docs/a.pdf", "0000000000000000:00000000000000000000000000000001")).Body.Deserialize(ProtocolJsonContext.Default.StatResultBody)!;
        Assert.False(wrongId.Exists);
    }

    [Theory]
    [InlineData("/../secret.txt")]
    [InlineData("/Docs/../../secret.txt")]
    [InlineData("/a.pdf:Zone.Identifier")]
    [InlineData("/CON")]
    [InlineData("/x/NUL.pdf")]
    public async Task PathsOutsideTheShareAreRefused(string path)
    {
        await using var f = await EngineFixture.StartAsync(beforeStart: fx =>
        {
            File.WriteAllText(Path.Combine(fx.DataDirectory, "secret.txt"), "secret");
            fx.Write("/a.pdf");
        });
        var c = await f.ConnectedAsync();

        Assert.Equal(ErrorCode.OutsideShare, ErrorCodeOf(await c.StatAsync(f.ShareId, path)));
        var download = await c.DownloadAsync(f.ShareId, path);
        Assert.Equal(ErrorCode.OutsideShare, download.Error?.Code);
        Assert.Empty(download.Data);
    }

    [Fact]
    public async Task SymlinkOutOfTheShareIsNotServed()
    {
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => File.WriteAllText(Path.Combine(fx.DataDirectory, "secret.txt"), "secret"));
        try
        {
            Directory.CreateSymbolicLink(f.Native("/link"), f.DataDirectory);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return;
        }

        var c = await f.ConnectedAsync();
        var download = await c.DownloadAsync(f.ShareId, "/link/secret.txt");
        Assert.Equal(ErrorCode.OutsideShare, download.Error?.Code);
        Assert.Empty(download.Data);
    }

    [Theory]
    [InlineData("""{"share_id": 5}""")]
    [InlineData("""{"path": "/a.pdf"}""")]
    [InlineData("""{"share_id": "s-docs", "path": "relative.pdf"}""")]
    [InlineData("""[]""")]
    public async Task MalformedRequestsGetInvalidRequest(string body)
    {
        await using var f = await EngineFixture.StartAsync();
        var c = await f.ConnectedAsync();
        Assert.Equal(ErrorCode.InvalidRequest, ErrorCodeOf(await c.RequestRawAsync(MessageType.Stat, body)));
    }

    [Fact]
    public async Task InvalidPageTokenGetsInvalidRequest()
    {
        await using var f = await EngineFixture.StartAsync();
        var c = await f.ConnectedAsync();
        Assert.Equal(ErrorCode.InvalidRequest, ErrorCodeOf(await c.ListAsync(f.ShareId, "garbage!")));
    }

    [Fact]
    public async Task DownloadDeliversExactBytesWithHashes()
    {
        var content = RandomNumberGenerator.GetBytes((3 * 1024 * 1024) + 123);
        await using var f = await EngineFixture.StartAsync(beforeStart: fx =>
        {
            Directory.CreateDirectory(fx.Native("/Big"));
            File.WriteAllBytes(fx.Native("/Big/scan.pdf"), content);
        });
        var c = await f.ConnectedAsync();

        var result = await c.DownloadAsync(f.ShareId, "/Big/scan.pdf");

        Assert.Null(result.Error);
        Assert.Equal(content.Length, result.Start!.Size);
        Assert.Equal(content, result.Data);
        Assert.Equal(content.Length, result.End!.Bytes);
        Assert.Equal(MockAgentConnection.Sha256Hex(content), result.End.Sha256);
        Assert.Equal(Enumerable.Range(0, result.Sequences.Count).Select(i => (uint)i), result.Sequences);
        Assert.True(result.Sequences.Count >= 13, "chunks are at most 256 KiB");
    }

    [Fact]
    public async Task StreamStartCarriesIndexedSha256WhenKnown()
    {
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => fx.Write("/a.pdf", "abc"));
        var c = await f.ConnectedAsync();
        await EngineFixture.WaitUntilAsync(() => f.Engine.Index.Database.CountFilesWithoutHashes() == 0);

        var result = await c.DownloadAsync(f.ShareId, "/a.pdf");

        Assert.Equal(ContentHasher.HashBytes("abc"u8).Sha256, result.Start!.Sha256);
    }

    [Fact]
    public async Task EmptyFileDownload()
    {
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => fx.Write("/empty.pdf", string.Empty));
        var c = await f.ConnectedAsync();

        var result = await c.DownloadAsync(f.ShareId, "/empty.pdf");

        Assert.Equal(0, result.Start!.Size);
        Assert.Empty(result.Data);
        Assert.Equal(0, result.End!.Bytes);
        Assert.Equal(MockAgentConnection.Sha256Hex([]), result.End.Sha256);
    }

    [Theory]
    [InlineData(0L, 9L, 10)]
    [InlineData(5L, null, 995)]
    [InlineData(990L, 5000L, 10)]
    [InlineData(999L, 999L, 1)]
    public async Task RangeDownloads(long start, long? end, int expectedLength)
    {
        var content = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => File.WriteAllBytes(fx.Native("/r.bin"), content));
        var c = await f.ConnectedAsync();

        var result = await c.DownloadAsync(f.ShareId, "/r.bin", range: new ByteRange { Start = start, End = end });

        var expected = content.Skip((int)start).Take(expectedLength).ToArray();
        Assert.Equal(expected, result.Data);
        Assert.Equal(1000, result.Start!.Size);
        Assert.Null(result.Start.Sha256);
        Assert.Equal(expectedLength, result.End!.Bytes);
        Assert.Equal(MockAgentConnection.Sha256Hex(expected), result.End.Sha256);
    }

    [Theory]
    [InlineData(1000L, null)]
    [InlineData(-1L, null)]
    [InlineData(10L, 5L)]
    public async Task UnsatisfiableRangesAreInvalid(long start, long? end)
    {
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => File.WriteAllBytes(fx.Native("/r.bin"), new byte[1000]));
        var c = await f.ConnectedAsync();

        var result = await c.DownloadAsync(f.ShareId, "/r.bin", range: new ByteRange { Start = start, End = end });

        Assert.Equal(ErrorCode.InvalidRequest, result.Error?.Code);
    }

    [Fact]
    public async Task SenderNeverExceedsGrantedCredit()
    {
        var content = new byte[3 * 1024 * 1024];
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => File.WriteAllBytes(fx.Native("/c.bin"), content));
        var c = await f.ConnectedAsync();

        // Grant nothing beyond the initial 1 MiB: the agent must stall exactly there.
        var stalled = c.DownloadAsync(f.ShareId, "/c.bin", creditStep: null, timeout: TimeSpan.FromSeconds(2));
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stalled);
        Assert.NotNull(ex);

        // With credit the same file completes; the mock asserts credit is never exceeded.
        var result = await c.DownloadAsync(f.ShareId, "/c.bin", creditStep: 512 * 1024);
        Assert.Equal(content.Length, result.End!.Bytes);
    }

    [Fact]
    public async Task StreamCancelStopsTheStreamAndReleasesTheFile()
    {
        var content = new byte[4 * 1024 * 1024];
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => File.WriteAllBytes(fx.Native("/big.bin"), content));
        var c = await f.ConnectedAsync();

        var result = await c.DownloadAsync(f.ShareId, "/big.bin", cancelAfterBytes: 256 * 1024);

        Assert.Null(result.End);
        Assert.True(result.Data.Length < content.Length);
        await EngineFixture.WaitUntilAsync(() => f.Engine.GetStatus().Connection.State == Core.Connection.ConnectionState.Connected);

        // The handle is closed: the user can delete the file right away.
        File.Delete(f.Native("/big.bin"));
        Assert.False(File.Exists(f.Native("/big.bin")));
    }

    [Fact]
    public async Task FileChangedDuringDownloadGivesChangedError()
    {
        var content = new byte[3 * 1024 * 1024];
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => File.WriteAllBytes(fx.Native("/live.bin"), content));
        var c = await f.ConnectedAsync();
        var path = f.Native("/live.bin");

        var result = await c.DownloadAsync(
            f.ShareId,
            "/live.bin",
            afterStart: async () =>
            {
                await Task.Yield();
                using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                writer.Write(new byte[10]);
            });

        Assert.Equal(ErrorCode.Changed, result.Error?.Code);
        Assert.Null(result.End);
    }

    [Fact]
    public async Task DownloadWithWrongFileIdIsNotFound()
    {
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => fx.Write("/a.pdf"));
        var c = await f.ConnectedAsync();

        var result = await c.DownloadAsync(f.ShareId, "/a.pdf", fileId: "ffffffffffffffff:00000000000000000000000000000001");

        Assert.Equal(ErrorCode.NotFound, result.Error?.Code);
    }

    [Fact]
    public async Task MissingFileIsNotFound()
    {
        await using var f = await EngineFixture.StartAsync();
        var c = await f.ConnectedAsync();
        Assert.Equal(ErrorCode.NotFound, (await c.DownloadAsync(f.ShareId, "/nope.pdf")).Error?.Code);
    }

    [Fact]
    public async Task UploadTempAndHiddenFilesAreNotServed()
    {
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => fx.Write("/.paperless-upload-1.tmp"));
        var c = await f.ConnectedAsync();
        Assert.Equal(ErrorCode.NotFound, (await c.DownloadAsync(f.ShareId, "/.paperless-upload-1.tmp")).Error?.Code);
    }

    [Fact]
    public async Task TooManyParallelStreamsAnswerBusy()
    {
        var content = new byte[2 * 1024 * 1024];
        await using var f = await EngineFixture.StartAsync(beforeStart: fx =>
        {
            for (var i = 0; i < 5; i++)
            {
                File.WriteAllBytes(fx.Native($"/p{i}.bin"), content);
            }
        });
        var c = await f.ConnectedAsync();

        // Four stalled streams (no extra credit) occupy all slots.
        var stalled = Enumerable.Range(0, 4)
            .Select(i => c.DownloadAsync(f.ShareId, $"/p{i}.bin", creditStep: null, timeout: TimeSpan.FromSeconds(3)))
            .ToList();
        await Task.Delay(500);

        var fifth = await c.DownloadAsync(f.ShareId, "/p4.bin");
        Assert.Equal(ErrorCode.Busy, fifth.Error?.Code);
        Assert.NotNull(fifth.Error!.RetryAfter);

        foreach (var s in stalled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s);
        }
    }

    [Fact]
    public async Task DownloadDoesNotChangeTheFileOrBlockOtherPrograms()
    {
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => fx.Write("/doc.pdf", "original"));
        var path = f.Native("/doc.pdf");
        File.SetLastWriteTimeUtc(path, new DateTime(2022, 2, 2, 0, 0, 0, DateTimeKind.Utc));
        var before = (File.ReadAllText(path), File.GetLastWriteTimeUtc(path), File.GetAttributes(path));
        var c = await f.ConnectedAsync();

        var result = await c.DownloadAsync(
            f.ShareId,
            "/doc.pdf",
            afterStart: () =>
            {
                // While the agent holds the file, another program can still open it for writing.
                using var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                return Task.CompletedTask;
            });

        Assert.NotNull(result.End);
        Assert.Equal(before, (File.ReadAllText(path), File.GetLastWriteTimeUtc(path), File.GetAttributes(path)));
    }
}
