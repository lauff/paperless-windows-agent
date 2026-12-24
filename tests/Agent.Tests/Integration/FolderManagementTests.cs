using System.Text.Json;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Integration;

/// <summary>#10: managing shared folders and the upload target through the engine.</summary>
public sealed class FolderManagementTests
{
    [Fact]
    public async Task RemovingAShareStopsServingItImmediatelyAndLeavesDiskUntouched()
    {
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => fx.Write("/a.pdf", "content"));
        var c = await f.ConnectedAsync();
        Assert.NotNull((await c.DownloadAsync(f.ShareId, "/a.pdf")).End);
        var before = Directory.GetFileSystemEntries(f.ShareRoot, "*", SearchOption.AllDirectories);

        await f.Engine.SetSharesAsync([]);

        Assert.Equal(ErrorCode.ShareUnknown, (await c.DownloadAsync(f.ShareId, "/a.pdf")).Error?.Code);
        var sharesChanged = await c.WaitForAsync(MessageType.SharesChanged);
        Assert.Empty(sharesChanged.Body.Deserialize(ProtocolJsonContext.Default.SharesChangedBody)!.Shares);
        Assert.Equal(before, Directory.GetFileSystemEntries(f.ShareRoot, "*", SearchOption.AllDirectories));
        Assert.Equal("content", File.ReadAllText(f.Native("/a.pdf")));
        Assert.Empty(f.Engine.GetStatus().Shares);
    }

    [Fact]
    public async Task RenamingAShareKeepsItsIdAndIndex()
    {
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => fx.Write("/a.pdf"));
        var c = await f.ConnectedAsync();
        var cursor = f.Engine.Index.Database.CurrentCursor();

        await f.Engine.SetSharesAsync([f.Engine.Settings.Shares[0] with { Name = "Meine Dokumente" }]);

        var message = await c.WaitForAsync(MessageType.SharesChanged);
        var share = Assert.Single(message.Body.Deserialize(ProtocolJsonContext.Default.SharesChangedBody)!.Shares);
        Assert.Equal(f.ShareId, share.ShareId);
        Assert.Equal("Meine Dokumente", share.Name);
        Assert.False(f.Engine.Index.Database.GetChanges(f.ShareId, cursor, 10).Reset);
    }

    [Fact]
    public async Task OverlappingFoldersAreRejected()
    {
        await using var f = await EngineFixture.StartAsync();
        var sub = f.Native("/sub");
        Directory.CreateDirectory(sub);

        await Assert.ThrowsAsync<ArgumentException>(() => f.Engine.SetSharesAsync(
            [.. f.Engine.Settings.Shares, new() { ShareId = "s-sub", Name = "sub", Path = sub }]));
        Assert.Single(f.Engine.Settings.Shares);
    }

    [Fact]
    public async Task ModeIsReportedAndPersisted()
    {
        await using var f = await EngineFixture.StartAsync();
        var c = await f.ConnectedAsync();
        Assert.False(Assert.Single(c.Hello!.Shares).UploadsAllowed);

        await f.Engine.SetModeAsync(f.ShareId, ShareMode.UploadOnly);

        var message = await c.WaitForAsync(MessageType.SharesChanged);
        Assert.True(Assert.Single(message.Body.Deserialize(ProtocolJsonContext.Default.SharesChangedBody)!.Shares).UploadsAllowed);
        Assert.Equal(ShareMode.UploadOnly, Assert.Single(f.Engine.GetStatus().Shares).Mode);
        Assert.Contains("\"mode\": \"upload_only\"", File.ReadAllText(f.Paths.SettingsFile), StringComparison.Ordinal);
        Assert.Contains("\"uploads_allowed\": true", File.ReadAllText(f.Paths.SettingsFile), StringComparison.Ordinal);

        await f.Engine.SetModeAsync(f.ShareId, ShareMode.ReadOnly);
        Assert.Equal(ShareMode.ReadOnly, Assert.Single(f.Engine.GetStatus().Shares).Mode);
        await Assert.ThrowsAsync<ArgumentException>(() => f.Engine.SetModeAsync("s-unknown", ShareMode.UploadOnly));
    }

    [Fact]
    public async Task RenamingAShareKeepsItsMode()
    {
        await using var f = await EngineFixture.StartAsync();
        await f.Engine.SetModeAsync(f.ShareId, ShareMode.UploadOnly);

        var shares = f.Engine.Settings.Shares.Select(s => s with { Name = "Renamed" }).ToList();
        await f.Engine.SetSharesAsync(shares);

        var share = Assert.Single(f.Engine.GetStatus().Shares);
        Assert.Equal("Renamed", share.Name);
        Assert.Equal(ShareMode.UploadOnly, share.Mode);
    }

    [Fact]
    public async Task PauseAndResumePersist()
    {
        await using var f = await EngineFixture.StartAsync();
        await f.Engine.SetPausedAsync(true);
        Assert.True(new Core.Configuration.SettingsStore(f.Paths).Load().Settings.Paused);
        await f.Engine.SetPausedAsync(false);
        Assert.False(f.Engine.GetStatus().Paused);
    }

    [Fact]
    public async Task StatusListsSharesWithServerStateAndFileCounts()
    {
        await using var f = await EngineFixture.StartAsync(beforeStart: fx =>
        {
            fx.Write("/a.pdf");
            fx.Write("/b.pdf");
        });
        await f.ConnectedAsync();

        var share = Assert.Single(f.Engine.GetStatus().Shares);
        Assert.Equal("enabled", share.ServerState);
        Assert.Equal(2, share.Files);
        Assert.Equal(Core.Indexing.ShareIndexState.Ready, share.IndexState);
    }
}
