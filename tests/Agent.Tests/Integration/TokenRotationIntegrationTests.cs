using System.Text.Json;
using PaperlessAgent.Core.Connection;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Integration;

/// <summary>rotate_token and revoked with disconnects at every step.</summary>
public sealed class TokenRotationIntegrationTests
{
    private static JsonElement Rotate(string token, DateTimeOffset oldValidUntil) =>
        JsonSerializer.SerializeToElement(new Dictionary<string, string>
        {
            ["token"] = token,
            ["old_valid_until"] = oldValidUntil.ToString("O"),
        });

    [Fact]
    public async Task DisconnectBeforeTheAckStillReconnects()
    {
        await using var f = await EngineFixture.StartAsync();
        var connection = await f.ConnectedAsync();
        var newToken = f.Server.IssueToken();

        // The server drops the connection right after sending rotate_token: the agent may or
        // may not have stored the token. Both tokens are valid during the grace period.
        var waiting = f.Server.WaitForConnectionAsync();
        await connection.SendAsync(MessageType.RotateToken, Rotate(newToken, DateTimeOffset.UtcNow.AddMinutes(10)), TestJson.Element);
        connection.Abort();

        await waiting.WaitAsync(TimeSpan.FromSeconds(15));
        await EngineFixture.WaitUntilAsync(() => f.Engine.Client.Status.State == ConnectionState.Connected);
        Assert.Contains(f.Engine.GetTarget()!.Token, new[] { f.Token, newToken });
    }

    [Fact]
    public async Task DisconnectAfterTheAckUsesTheNewToken()
    {
        await using var f = await EngineFixture.StartAsync();
        var connection = await f.ConnectedAsync();
        var newToken = f.Server.IssueToken();

        var reply = await connection.SendAndWaitReplyAsync(MessageType.RotateToken, Rotate(newToken, DateTimeOffset.UtcNow.AddMinutes(10)), TestJson.Element);
        Assert.Equal(MessageType.RotateAck, reply.Type);

        f.Server.Options.ValidTokens.TryRemove(f.Token, out _);
        var waiting = f.Server.WaitForConnectionAsync();
        connection.Abort();

        await waiting.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(newToken, f.Engine.GetTarget()!.Token);
        Assert.Equal(0, f.Server.RejectedAttempts);
    }

    [Fact]
    public async Task RejectedNewTokenFallsBackToThePreviousOneDuringGrace()
    {
        await using var f = await EngineFixture.StartAsync();
        var connection = await f.ConnectedAsync();
        var newToken = f.Server.IssueToken();
        var reply = await connection.SendAndWaitReplyAsync(MessageType.RotateToken, Rotate(newToken, DateTimeOffset.UtcNow.AddMinutes(10)), TestJson.Element);
        Assert.Equal(MessageType.RotateAck, reply.Type);

        // The server lost the new token (e.g. its transaction was rolled back).
        f.Server.Options.ValidTokens.TryRemove(newToken, out _);
        var waiting = f.Server.WaitForConnectionAsync();
        connection.Abort();

        await waiting.WaitAsync(TimeSpan.FromSeconds(15));
        await EngineFixture.WaitUntilAsync(() => f.Engine.Client.Status.State == ConnectionState.Connected);
        Assert.Equal(f.Token, f.Engine.GetTarget()!.Token);
        Assert.Equal(1, f.Server.RejectedAttempts);
        Assert.False(File.Exists(f.Paths.PreviousTokenFile));
    }

    [Fact]
    public async Task RejectedNewTokenAfterGraceRequiresPairing()
    {
        await using var f = await EngineFixture.StartAsync();
        var connection = await f.ConnectedAsync();
        var newToken = f.Server.IssueToken();
        var reply = await connection.SendAndWaitReplyAsync(MessageType.RotateToken, Rotate(newToken, DateTimeOffset.UtcNow.AddSeconds(-1)), TestJson.Element);
        Assert.Equal(MessageType.RotateAck, reply.Type);

        f.Server.Options.ValidTokens.TryRemove(newToken, out _);
        connection.Abort();

        await EngineFixture.WaitUntilAsync(() => f.Engine.Client.Status.State == ConnectionState.PairingRequired);
        var attempts = f.Server.ConnectionAttempts;
        await Task.Delay(1000);
        Assert.Equal(attempts, f.Server.ConnectionAttempts);
    }

    [Fact]
    public async Task InvalidRotationIsRefusedAndKeepsTheToken()
    {
        await using var f = await EngineFixture.StartAsync();
        var connection = await f.ConnectedAsync();

        var reply = await connection.SendAndWaitReplyAsync(
            MessageType.RotateToken,
            JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["token"] = " " }),
            TestJson.Element);

        Assert.Equal(MessageType.Error, reply.Type);
        Assert.Equal(f.Token, f.Engine.GetTarget()!.Token);
    }

    [Fact]
    public async Task RevokedDeletesBothTokensAndStopsReconnecting()
    {
        await using var f = await EngineFixture.StartAsync();
        var connection = await f.ConnectedAsync();
        var newToken = f.Server.IssueToken();
        await connection.SendAndWaitReplyAsync(MessageType.RotateToken, Rotate(newToken, DateTimeOffset.UtcNow.AddMinutes(10)), TestJson.Element);
        Assert.True(File.Exists(f.Paths.PreviousTokenFile));

        await connection.SendAsync(MessageType.Revoked, new EmptyBody(), ProtocolJsonContext.Default.EmptyBody);
        await connection.CloseAsync(CloseCode.Unauthorized, "revoked");

        await EngineFixture.WaitUntilAsync(() => f.Engine.Client.Status.State == ConnectionState.PairingRequired);
        Assert.False(File.Exists(f.Paths.TokenFile));
        Assert.False(File.Exists(f.Paths.PreviousTokenFile));
        var attempts = f.Server.ConnectionAttempts;
        await Task.Delay(1000);
        Assert.Equal(attempts, f.Server.ConnectionAttempts);
        Assert.False(f.Engine.GetStatus().Paired);
    }
}
