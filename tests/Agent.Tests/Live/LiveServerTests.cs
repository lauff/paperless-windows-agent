using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Connection;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.Core.Pairing;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Live;

/// <summary>
/// The agent engine against the fork's real server (#33): pairing, handshake, share reports and
/// the server's share states. Run in CI by the "live server" job, which starts the fork from source.
/// </summary>
[Trait("Category", "Live")]
[Collection("Live server")]
public sealed class LiveServerTests
{
    [LiveFact]
    public async Task PairsConnectsAndReportsTheShare()
    {
        using var server = LiveServer.FromEnvironment();
        await using var agent = await LiveAgent.StartAsync();
        var (id, code, pairUrl) = await server.CreatePairingCodeAsync();
        Assert.True(PairingLink.TryParse(pairUrl, out var url, out var normalized), pairUrl);
        Assert.Equal(PairingLink.TryNormalizeCode(code, out var c) ? c : null, normalized);

        var result = await agent.Engine.PairAsync(url, normalized);

        Assert.True(result.Succeeded, $"{result.Outcome}: {result.Detail}");
        var device = result.Device!.Value;
        await agent.ConnectedAsync();
        var used = await server.GetPairingCodeAsync(id);
        Assert.NotNull(used["used"]);
        Assert.Equal(device, used["device"]!.GetValue<int>());

        var reported = await WaitForAsync(() => server.GetShareAsync(device, agent.ShareId), s => s is not null);
        Assert.Equal("pending", reported!["state"]!.GetValue<string>());
        Assert.False(reported["uploads_allowed"]!.GetValue<bool>());

        var info = await WaitForAsync(() => server.GetDeviceAsync(device), d => d?["status"]?.GetValue<string>() == "online");
        Assert.Equal("online", info!["status"]!.GetValue<string>());
        Assert.False(File.ReadAllText(agent.Paths.SettingsFile).Contains(result.DeviceToken!, StringComparison.Ordinal));
    }

    [LiveFact]
    public async Task ShareStatesAndUploadFlagFollowBothSides()
    {
        using var server = LiveServer.FromEnvironment();
        await using var agent = await LiveAgent.StartAsync();
        var device = await agent.PairAsync(server);
        var share = await WaitForAsync(() => server.GetShareAsync(device, agent.ShareId), s => s is not null);
        var shareNumber = share!["id"]!.GetValue<int>();

        // The user allows uploads on the PC: the server shows the flag (read-only there).
        await agent.Engine.SetModeAsync(agent.ShareId, ShareMode.UploadOnly);
        await WaitForAsync(() => server.GetShareAsync(device, agent.ShareId), s => s?["uploads_allowed"]?.GetValue<bool>() == true);

        // The admin enables the share: the agent gets shares_state without asking.
        await server.EnableShareAsync(shareNumber, "pc" + device);
        await EngineFixture.WaitUntilAsync(() => ServerState(agent) == ShareState.Enabled, because: "share not enabled on the agent");

        await server.DisableShareAsync(shareNumber);
        await EngineFixture.WaitUntilAsync(() => ServerState(agent) == ShareState.Disabled, because: "share not disabled on the agent");
    }

    [LiveFact]
    public async Task FolderAddedWhileConnectedGetsAServerState()
    {
        using var server = LiveServer.FromEnvironment();
        await using var agent = await LiveAgent.StartAsync();
        var device = await agent.PairAsync(server);
        await EngineFixture.WaitUntilAsync(() => ServerState(agent) == ShareState.Pending, because: "first share has no state");

        // The user adds a second folder in the tray while the agent is connected.
        var second = Directory.CreateDirectory(Path.Combine(agent.ShareRoot, "..", "Scans")).FullName;
        var shares = agent.Engine.Settings.Shares.Append(new ShareSettings { ShareId = "s-scans-" + device, Name = "Scans", Path = second }).ToList();
        await agent.Engine.SetSharesAsync(shares);

        await EngineFixture.WaitUntilAsync(
            () => agent.Engine.GetStatus().Shares.Single(s => s.ShareId == "s-scans-" + device).ServerState == ShareState.Pending,
            because: "added folder was not reported");
        Assert.NotNull(await server.GetShareAsync(device, "s-scans-" + device));
    }

    [LiveFact]
    public async Task RePairingKeepsTheDeviceAndRevokingStopsIt()
    {
        using var server = LiveServer.FromEnvironment();
        await using var agent = await LiveAgent.StartAsync();
        var first = await agent.PairAsync(server);

        // Pairing the same PC again (same device id) keeps its device on the server.
        var second = await agent.PairAsync(server);
        Assert.Equal(first, second);

        await server.RevokeAsync(second);

        await EngineFixture.WaitUntilAsync(
            () => agent.Engine.Client.Status.State == ConnectionState.PairingRequired,
            because: "agent did not stop after the token was revoked");
        var info = await server.GetDeviceAsync(second);
        Assert.Equal("revoked", info!["status"]!.GetValue<string>());
    }

    [LiveFact]
    public async Task WrongCodeIsRejectedWithTheServerMessage()
    {
        using var server = LiveServer.FromEnvironment();
        await using var agent = await LiveAgent.StartAsync();

        // A code that cannot exist: valid alphabet, but never issued (40 bits of randomness).
        var result = await agent.Engine.PairAsync(server.BaseUrl, "ZZZZ-ZZZZ");

        Assert.Equal(PairingOutcome.InvalidCode, result.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(result.Detail));
        Assert.False(agent.Engine.GetStatus().Paired);
    }

    private static string? ServerState(LiveAgent agent) =>
        agent.Engine.GetStatus().Shares.Single(s => s.ShareId == agent.ShareId).ServerState;

    private static async Task<T> WaitForAsync<T>(Func<Task<T>> read, Func<T, bool> done, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        var value = await read();
        while (!done(value) && DateTime.UtcNow < until)
        {
            await Task.Delay(200);
            value = await read();
        }

        Assert.True(done(value), $"Server did not reach the expected state in time: {value}");
        return value;
    }
}

/// <summary>An agent engine with one share and no pairing, for the live tests.</summary>
internal sealed class LiveAgent : IAsyncDisposable
{
    private readonly TempDirectory _dir = new();

    private LiveAgent()
    {
        ShareRoot = _dir.Combine("Documents");
        Directory.CreateDirectory(ShareRoot);
        Paths = new AgentPaths(_dir.Combine("data"));
    }

    public AgentEngine Engine { get; private set; } = null!;

    public AgentPaths Paths { get; }

    public string ShareRoot { get; }

    /// <summary>Unique per test, so runs against the same server do not see each other's shares.</summary>
    public string ShareId { get; } = "s-" + Guid.NewGuid().ToString("N")[..12];

    public static async Task<LiveAgent> StartAsync(IReadOnlyDictionary<string, string>? files = null)
    {
        var agent = new LiveAgent();
        foreach (var (path, content) in files ?? new Dictionary<string, string> { ["/invoice.pdf"] = "%PDF-1.4 live test" })
        {
            agent.Write(path, content);
        }

        new SettingsStore(agent.Paths).Save(new AgentSettings
        {
            Shares = [new ShareSettings { ShareId = agent.ShareId, Name = "Documents", Path = agent.ShareRoot }],
        });
        agent.Engine = new AgentEngine(new AgentEngineOptions
        {
            Paths = agent.Paths,
            TokenProtector = new FakeTokenProtector(),
            Backoff = new Backoff(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)),
            HostName = "LIVE-TEST-PC",
        });
        await agent.Engine.StartAsync();
        return agent;
    }

    /// <summary>Pairs with a fresh code and waits for the connection; returns the server's device number.</summary>
    public async Task<int> PairAsync(LiveServer server)
    {
        var (_, code, _) = await server.CreatePairingCodeAsync();
        var result = await Engine.PairAsync(server.BaseUrl, code);
        Assert.True(result.Succeeded, $"{result.Outcome}: {result.Detail}");
        await ConnectedAsync();
        return result.Device!.Value;
    }

    public string Native(string relative) => Path.Combine([ShareRoot, .. relative.TrimStart('/').Split('/')]);

    /// <summary>The user creates or changes a file in the share.</summary>
    public void Write(string relative, string content)
    {
        var path = Native(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public Task ConnectedAsync() =>
        EngineFixture.WaitUntilAsync(() => Engine.Client.Status.State == ConnectionState.Connected, because: "agent did not connect");

    public async ValueTask DisposeAsync()
    {
        await Engine.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _dir.Dispose();
    }
}
