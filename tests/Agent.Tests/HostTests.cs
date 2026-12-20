using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Connection;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.Host;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests;

public sealed class HostTests
{
    [Fact]
    public async Task HostStartsEngineUnpairedAndStopsCleanly()
    {
        using var dir = new TempDirectory();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Services.AddAgentEngine(new AgentPaths(dir.Path));
        using var host = builder.Build();

        await host.StartAsync();
        var status = host.Services.GetRequiredService<IAgentStatus>();
        await EngineFixture.WaitUntilAsync(() => status.GetStatus().Connection.State == ConnectionState.PairingRequired);
        Assert.False(status.GetStatus().Paired);
        Assert.True(File.Exists(Path.Combine(dir.Path, "settings.json")));
        Assert.Same(status, host.Services.GetRequiredService<IAgentControl>());

        await host.StopAsync();
        await host.Services.GetRequiredService<AgentEngine>().DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void ValidateSharesRejectsDuplicatesAndOverlaps()
    {
        var root = Path.Combine(Path.GetTempPath(), "x");
        Assert.Throws<ArgumentException>(() => AgentEngine.ValidateShares(
            [new() { ShareId = "s-1", Name = "a", Path = root }, new() { ShareId = "s-1", Name = "b", Path = root + "2" }]));
        Assert.Throws<ArgumentException>(() => AgentEngine.ValidateShares(
            [new() { ShareId = "s-1", Name = "a", Path = root }, new() { ShareId = "s-2", Name = "b", Path = Path.Combine(root, "sub") }]));
        Assert.Throws<ArgumentException>(() => AgentEngine.ValidateShares(
            [new() { ShareId = "s-1", Name = "", Path = root }]));
        AgentEngine.ValidateShares(
            [new() { ShareId = "s-1", Name = "a", Path = root }, new() { ShareId = "s-2", Name = "b", Path = root + "2" }]);
    }
}
