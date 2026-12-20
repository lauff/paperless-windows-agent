using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Connection;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.Core.Updates;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Updates;

/// <summary>The engine wires the updater: setting, status, idle detection and the 4426 trigger.</summary>
public sealed class EngineUpdateTests
{
    [Fact]
    public async Task ServerRequiringANewerAgentTriggersAnUpdateCheck()
    {
        var s = new UpdateScenario();
        await using var f = await EngineFixture.StartAsync(
            o => o.CloseOnHello = CloseCode.UnsupportedVersion,
            configureEngine: o => o with { Updates = s.Options() });

        await EngineFixture.WaitUntilAsync(() => f.Engine.Client.Status.State == ConnectionState.UpdateRequired);
        await EngineFixture.WaitUntilAsync(() => f.Engine.GetStatus().Update?.Phase == UpdatePhase.Installing);
        Assert.Equal(1, s.Feed.Calls);
        Assert.Single(s.Installer.Installs);
        Assert.StartsWith(f.Paths.UpdateDirectory, s.Installer.Installs[0].Package, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AutoUpdateSettingIsPersistedAndHonoured()
    {
        var s = new UpdateScenario();
        await using var f = await EngineFixture.StartAsync(configureEngine: o => o with { Updates = s.Options() });
        Assert.True(f.Engine.GetStatus().AutoUpdate);

        await f.Engine.SetAutoUpdateAsync(false);
        Assert.False(f.Engine.GetStatus().AutoUpdate);
        Assert.False(new SettingsStore(f.Paths).Load().Settings.AutoUpdate);

        f.Engine.CheckForUpdates();
        await EngineFixture.WaitUntilAsync(() => f.Engine.GetStatus().Update?.Phase == UpdatePhase.Available);
        Assert.Empty(s.Installer.Installs);
    }

    [Fact]
    public async Task UpdateWaitsForARunningDownload()
    {
        var s = new UpdateScenario();
        await using var f = await EngineFixture.StartAsync(
            beforeStart: fx => fx.Write("/big.pdf", new string('x', 3 * 1024 * 1024)),
            configureEngine: o => o with { Updates = s.Options() });
        var c = await f.ConnectedAsync();

        // A download that never gets more credit than the initial window stays active.
        var download = c.DownloadAsync(f.ShareId, "/big.pdf", creditStep: null, timeout: TimeSpan.FromSeconds(5));
        await EngineFixture.WaitUntilAsync(() => f.Engine.Client is not null && ActiveStreams(f) == 1, because: "download active");
        f.Engine.CheckForUpdates();
        await EngineFixture.WaitUntilAsync(() => f.Engine.GetStatus().Update?.Phase == UpdatePhase.WaitingForIdle, because: $"waiting, phase {f.Engine.GetStatus().Update}");
        Assert.Empty(s.Installer.Installs);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        c.Abort();
        await EngineFixture.WaitUntilAsync(() => f.Engine.GetStatus().Update?.Phase == UpdatePhase.Installing, because: $"installing, phase {f.Engine.GetStatus().Update}, streams {ActiveStreams(f)}");
        Assert.Single(s.Installer.Installs);
    }

    private static int ActiveStreams(EngineFixture f) => f.Engine.IsIdle ? 0 : 1;

    [Fact]
    public async Task WithoutUpdateOptionsThereIsNoUpdater()
    {
        await using var f = await EngineFixture.StartAsync();
        Assert.Null(f.Engine.GetStatus().Update);
        f.Engine.CheckForUpdates(); // no-op
        Assert.False(Directory.Exists(f.Paths.UpdateDirectory));
    }
}
