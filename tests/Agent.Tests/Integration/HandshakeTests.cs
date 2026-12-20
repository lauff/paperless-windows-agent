using System.Text.Json;
using PaperlessAgent.Core;
using PaperlessAgent.Core.Connection;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Integration;

public sealed class HandshakeTests
{
    [Fact]
    public async Task HelloCarriesDeviceSharesAndFeatures()
    {
        await using var f = await EngineFixture.StartAsync();
        var connection = await f.ConnectedAsync();

        var hello = connection.Hello!;
        Assert.Equal(f.Engine.Settings.DeviceId, hello.DeviceId);
        Assert.Equal(AgentInfo.Version, hello.AgentVersion);
        Assert.Equal([1], hello.Protocol);
        Assert.Equal("TEST-PC", hello.Hostname);
        Assert.Contains("range", hello.Features);
        Assert.Contains("hash_quick_xor", hello.Features);
        Assert.Contains("upload", hello.Features);
        Assert.Equal(4, hello.MaxParallelStreams);
        var share = Assert.Single(hello.Shares);
        Assert.Equal(f.ShareId, share.ShareId);
        Assert.Equal("Documents", share.Name);
        Assert.Equal(f.ShareRoot, share.NativeRoot);
        Assert.False(share.UploadsAllowed);
    }

    [Fact]
    public async Task WelcomeStatesAreShownInStatus()
    {
        await using var f = await EngineFixture.StartAsync(o => o.DefaultShareState = "pending");
        await f.ConnectedAsync();

        var status = f.Engine.GetStatus();
        Assert.Equal(ConnectionState.Connected, status.Connection.State);
        Assert.True(status.Paired);
        Assert.Equal("pending", Assert.Single(status.Shares).ServerState);
    }

    [Fact]
    public async Task HeartbeatsAreSentAtTheServerInterval()
    {
        await using var f = await EngineFixture.StartAsync(o => o.HeartbeatInterval = 1);
        var connection = await f.ConnectedAsync();

        var heartbeat = await connection.WaitForAsync(MessageType.Heartbeat, timeout: TimeSpan.FromSeconds(5));
        var body = heartbeat.Body.Deserialize(ProtocolJsonContext.Default.HeartbeatBody)!;
        Assert.False(body.Paused);
        Assert.True(body.HashingPending >= 0);
    }

    [Fact]
    public async Task PausedStateIsReportedInHeartbeat()
    {
        await using var f = await EngineFixture.StartAsync(o => o.HeartbeatInterval = 1);
        var connection = await f.ConnectedAsync();
        await f.Engine.SetPausedAsync(true);

        await connection.WaitForAsync(MessageType.Heartbeat, m => m.Body.GetProperty("paused").GetBoolean(), TimeSpan.FromSeconds(5));
        Assert.True(f.Engine.GetStatus().Paused);
    }

    [Fact]
    public async Task NotPairedMeansNoConnectionAttempt()
    {
        await using var f = await EngineFixture.StartAsync(paired: false);
        await EngineFixture.WaitUntilAsync(() => f.Engine.Client.Status.State == ConnectionState.PairingRequired);
        await Task.Delay(300);
        Assert.Equal(0, f.Server.ConnectionAttempts);
    }

    [Fact]
    public async Task InvalidTokenLeadsToPairingRequiredWithoutRetries()
    {
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => fx.Server.Options.ValidTokens.Clear());
        await EngineFixture.WaitUntilAsync(() => f.Engine.Client.Status.State == ConnectionState.PairingRequired);
        var attempts = f.Server.ConnectionAttempts;
        await Task.Delay(800);
        Assert.Equal(attempts, f.Server.ConnectionAttempts);
    }

    [Fact]
    public async Task Close4401StopsReconnecting()
    {
        await using var f = await EngineFixture.StartAsync();
        var connection = await f.ConnectedAsync();
        var attempts = f.Server.ConnectionAttempts;

        await connection.CloseAsync(CloseCode.Unauthorized, "unauthorized");

        await EngineFixture.WaitUntilAsync(() => f.Engine.Client.Status.State == ConnectionState.PairingRequired);
        await Task.Delay(800);
        Assert.Equal(attempts, f.Server.ConnectionAttempts);
    }

    [Fact]
    public async Task Close4426MeansUpdateRequired()
    {
        await using var f = await EngineFixture.StartAsync(o => o.CloseOnHello = CloseCode.UnsupportedVersion);
        await EngineFixture.WaitUntilAsync(() => f.Engine.Client.Status.State == ConnectionState.UpdateRequired);
        var attempts = f.Server.ConnectionAttempts;
        await Task.Delay(800);
        Assert.Equal(attempts, f.Server.ConnectionAttempts);
    }

    [Fact]
    public async Task UnsupportedWelcomeProtocolIsAProtocolErrorAndRetried()
    {
        await using var f = await EngineFixture.StartAsync(o => o.WelcomeProtocol = 2);
        await EngineFixture.WaitUntilAsync(() => f.Server.ConnectionAttempts >= 2);
        Assert.NotEqual(ConnectionState.Connected, f.Engine.Client.Status.State);
    }

    [Fact]
    public async Task ReconnectsAfterNetworkLoss()
    {
        await using var f = await EngineFixture.StartAsync();
        var first = await f.ConnectedAsync();
        var waiting = f.Server.WaitForConnectionAsync();

        first.Abort();

        var second = await waiting;
        Assert.NotSame(first, second);
        await EngineFixture.WaitUntilAsync(() => f.Engine.Client.Status.State == ConnectionState.Connected);
    }

    [Fact]
    public async Task ReconnectsAfterServerClose()
    {
        await using var f = await EngineFixture.StartAsync();
        var first = await f.ConnectedAsync();
        var waiting = f.Server.WaitForConnectionAsync();

        await first.CloseAsync(CloseCode.ServerShutdown, "restart");

        Assert.NotSame(first, await waiting);
    }

    [Fact]
    public async Task ReplacedConnectionBacksOff()
    {
        await using var f = await EngineFixture.StartAsync();
        var connection = await f.ConnectedAsync();

        await connection.CloseAsync(CloseCode.Replaced, "replaced");

        await EngineFixture.WaitUntilAsync(() => f.Engine.Client.Status.State == ConnectionState.Offline);
        var next = f.Engine.Client.Status.NextAttempt!.Value - DateTimeOffset.UtcNow;
        Assert.True(next > TimeSpan.FromSeconds(20), $"next attempt in {next}");
    }

    [Fact]
    public async Task ReconnectNowSkipsTheBackoff()
    {
        await using var f = await EngineFixture.StartAsync();
        var connection = await f.ConnectedAsync();
        var waiting = f.Server.WaitForConnectionAsync();
        await connection.CloseAsync(CloseCode.Replaced, "replaced");
        await EngineFixture.WaitUntilAsync(() => f.Engine.Client.Status.State == ConnectionState.Offline);

        f.Engine.ReconnectNow();

        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RevokedDeletesTheTokenAndRequiresPairing()
    {
        await using var f = await EngineFixture.StartAsync();
        var connection = await f.ConnectedAsync();

        await connection.SendAsync(MessageType.Revoked, new EmptyBody(), ProtocolJsonContext.Default.EmptyBody);
        await connection.CloseAsync(CloseCode.Unauthorized, "revoked");

        await EngineFixture.WaitUntilAsync(() => f.Engine.Client.Status.State == ConnectionState.PairingRequired);
        Assert.False(f.Engine.GetStatus().Paired);
        Assert.False(File.Exists(f.Paths.TokenFile));
    }

    [Fact]
    public async Task RotateTokenStoresTheNewTokenAndAcks()
    {
        await using var f = await EngineFixture.StartAsync();
        var connection = await f.ConnectedAsync();
        var newToken = f.Server.IssueToken();

        var reply = await connection.SendAndWaitReplyAsync(
            MessageType.RotateToken,
            JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["token"] = newToken, ["old_valid_until"] = "2030-01-01T00:00:00Z" }),
            TestJson.Element);

        Assert.Equal(MessageType.RotateAck, reply.Type);
        Assert.Equal(newToken, f.Engine.GetTarget()!.Token);

        // The next connection uses the new token.
        f.Server.Options.ValidTokens.TryRemove(f.Token, out _);
        var waiting = f.Server.WaitForConnectionAsync();
        connection.Abort();
        await waiting;
    }

    [Fact]
    public async Task ConfigureUpdatesHintsAndIsAcknowledged()
    {
        await using var f = await EngineFixture.StartAsync();
        var connection = await f.ConnectedAsync();

        var reply = await connection.SendAndWaitReplyAsync(
            MessageType.Configure,
            new WelcomeBody { HeartbeatInterval = 15, Hints = new Dictionary<string, ShareHints> { [f.ShareId] = new() { Exclude = ["**/*.mp4"] } } },
            ProtocolJsonContext.Default.WelcomeBody);

        Assert.Equal(MessageType.ConfigureAck, reply.Type);
    }

    [Fact]
    public async Task UnknownMessageTypeIsAnsweredWithInvalidRequest()
    {
        await using var f = await EngineFixture.StartAsync();
        var connection = await f.ConnectedAsync();

        var reply = await connection.RequestRawAsync("teleport", "{}");

        Assert.Equal(MessageType.Error, reply.Type);
        Assert.Equal(ErrorCode.InvalidRequest, reply.Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task UploadIsRefusedWhenTheShareDoesNotAllowUploads()
    {
        await using var f = await EngineFixture.StartAsync();
        var connection = await f.ConnectedAsync();

        var reply = await connection.RequestRawAsync(MessageType.Upload, """{"share_id":"s-docs","folder":"/","name":"x.pdf","size":1,"sha256":"6b86b273ff34fce19d6b804eff5a3f5747ada4eaa22f1d49c01e52ddb7875b4b"}""");

        Assert.Equal(ErrorCode.UploadNotAllowed, reply.Body.GetProperty("code").GetString());
        Assert.Empty(Directory.GetFiles(f.ShareRoot, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task SharesChangedIsSentWhenTheUserChangesFolders()
    {
        await using var f = await EngineFixture.StartAsync();
        var connection = await f.ConnectedAsync();
        var extra = Path.Combine(f.DataDirectory, "Scans");
        Directory.CreateDirectory(extra);
        f.Server.Options.ShareStates["s-scans"] = "pending";

        await f.Engine.SetSharesAsync([.. f.Engine.Settings.Shares, new() { ShareId = "s-scans", Name = "Scans", Path = extra }]);

        var message = await connection.WaitForAsync(MessageType.SharesChanged);
        var body = message.Body.Deserialize(ProtocolJsonContext.Default.SharesChangedBody)!;
        Assert.Equal(2, body.Shares.Count);
        await EngineFixture.WaitUntilAsync(() => f.Engine.GetStatus().Shares.Any(s => s.ShareId == "s-scans" && s.ServerState == "pending"));
    }
}
