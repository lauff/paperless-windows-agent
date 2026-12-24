using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Connection;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.MockServer;

namespace PaperlessAgent.Tests.Support;

/// <summary>A running mock server plus an agent engine with one share, wired together.</summary>
public sealed class EngineFixture : IAsyncDisposable
{
    private readonly TempDirectory _dir = new();

    private EngineFixture(MockPaperlessServer server)
    {
        Server = server;
        ShareRoot = _dir.Combine("Documents");
        Directory.CreateDirectory(ShareRoot);
        Paths = new AgentPaths(_dir.Combine("data"));
    }

    public MockPaperlessServer Server { get; }

    public AgentPaths Paths { get; }

    public string ShareRoot { get; }

    public string ShareId { get; } = "s-docs";

    public AgentEngine Engine { get; private set; } = null!;

    public string Token { get; private set; } = string.Empty;

    public string DataDirectory => _dir.Path;

    public static async Task<EngineFixture> StartAsync(
        Action<MockServerOptions>? configureServer = null,
        Action<EngineFixture>? beforeStart = null,
        bool paired = true,
        bool watch = true,
        bool startEngine = true,
        Func<AgentEngineOptions, AgentEngineOptions>? configureEngine = null)
    {
        var options = new MockServerOptions { HeartbeatInterval = 30 };
        configureServer?.Invoke(options);
        var server = await MockPaperlessServer.StartAsync(options);
        var fixture = new EngineFixture(server);
        new SettingsStore(fixture.Paths).Save(new AgentSettings
        {
            ServerUrl = paired ? server.BaseUrl : null,
            Shares = [new ShareSettings { ShareId = fixture.ShareId, Name = "Documents", Path = fixture.ShareRoot, Mode = ShareMode.ReadOnly }],
        });
        if (paired)
        {
            fixture.Token = server.IssueToken();
            new Core.Security.TokenStore(fixture.Paths, new FakeTokenProtector()).Write(fixture.Token);
        }

        beforeStart?.Invoke(fixture);
        var engineOptions = new AgentEngineOptions
        {
            Paths = fixture.Paths,
            TokenProtector = new FakeTokenProtector(),
            Backoff = new Backoff(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(400)),
            Watch = watch,
            HostName = "TEST-PC",
        };
        fixture.Engine = new AgentEngine(configureEngine?.Invoke(engineOptions) ?? engineOptions);
        if (startEngine)
        {
            await fixture.Engine.StartAsync();
        }

        return fixture;
    }

    public string Write(string relative, string content = "x")
    {
        var path = Path.Combine([ShareRoot, .. relative.TrimStart('/').Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public string Native(string relative) => Path.Combine([ShareRoot, .. relative.TrimStart('/').Split('/')]);

    public async Task<MockAgentConnection> ConnectedAsync()
    {
        var waiting = Server.WaitForConnectionAsync();
        var connection = Server.Current is { IsClosed: false } current ? current : await waiting;
        await WaitUntilAsync(() => Engine.Client.Status.State == ConnectionState.Connected);
        return connection;
    }

    public static async Task WaitUntilAsync(Func<bool> condition, int seconds = 20, string? because = null)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.True(condition(), because ?? "Condition not met in time.");
    }

    public async ValueTask DisposeAsync()
    {
        await Engine.DisposeAsync();
        await Server.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _dir.Dispose();
    }
}
