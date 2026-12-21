using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Connection;
using PaperlessAgent.Core.Pairing;
using PaperlessAgent.MockServer;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Integration;

public sealed class PairingAndTlsTests
{
    [Fact]
    public async Task PairingStoresTokenAndConnects()
    {
        await using var f = await EngineFixture.StartAsync(paired: false);
        var code = f.Server.CreatePairingCode();
        Assert.True(PairingLink.TryParse($"{f.Server.BaseUrl}#pair={code}", out var url, out var normalized));

        var result = await f.Engine.PairAsync(url, normalized);

        Assert.True(result.Succeeded, result.Detail);
        Assert.Equal(PairingOutcome.Success, result.Outcome);
        await f.ConnectedAsync();
        var status = f.Engine.GetStatus();
        Assert.True(status.Paired);
        Assert.Equal(url, status.ServerUrl);
        Assert.Equal(f.Server.WebSocketUrl, f.Engine.Settings.WebSocketUrl);
        Assert.NotNull(f.Engine.Settings.ServerDeviceNumber);

        var request = Assert.Single(f.Server.PairingRequests);
        Assert.Equal(normalized, request["code"]!.GetValue<string>());
        Assert.Equal(f.Engine.Settings.DeviceId, request["device_id"]!.GetValue<string>());
        Assert.Equal("TEST-PC", request["device_name"]!.GetValue<string>());

        // The token is stored encrypted, never in the settings file.
        Assert.DoesNotContain(result.DeviceToken!, File.ReadAllText(f.Paths.SettingsFile), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CodesAreSingleUse()
    {
        await using var f = await EngineFixture.StartAsync(paired: false);
        var code = PairingLink.TryNormalizeCode(f.Server.CreatePairingCode(), out var c) ? c : throw new InvalidOperationException();

        Assert.True((await f.Engine.PairAsync(f.Server.BaseUrl, c)).Succeeded);
        Assert.Equal(PairingOutcome.InvalidCode, (await f.Engine.PairAsync(f.Server.BaseUrl, c)).Outcome);
        Assert.NotNull(code);
    }

    [Fact]
    public async Task WrongCodeIsReportedAndRateLimited()
    {
        await using var f = await EngineFixture.StartAsync(o => o.PairingRateLimit = 2, paired: false);

        Assert.Equal(PairingOutcome.InvalidCode, (await f.Engine.PairAsync(f.Server.BaseUrl, "AAAA-AAAA")).Outcome);
        Assert.Equal(PairingOutcome.InvalidCode, (await f.Engine.PairAsync(f.Server.BaseUrl, "AAAA-AAAB")).Outcome);
        var limited = await f.Engine.PairAsync(f.Server.BaseUrl, "AAAA-AAAC");

        Assert.Equal(PairingOutcome.RateLimited, limited.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(60), limited.RetryAfter);
        Assert.False(f.Engine.GetStatus().Paired);
    }

    [Fact]
    public async Task WrongCodeCarriesTheServerMessage()
    {
        await using var f = await EngineFixture.StartAsync(paired: false);

        var result = await f.Engine.PairAsync(f.Server.BaseUrl, "AAAA-AAAA");

        Assert.Equal(PairingOutcome.InvalidCode, result.Outcome);
        Assert.Equal("The pairing code is wrong, expired or already used.", result.Detail);
    }

    [Fact]
    public async Task RejectedDeviceFieldsAreNotReportedAsAWrongCode()
    {
        await using var f = await EngineFixture.StartAsync(paired: false);
        var code = PairingLink.TryNormalizeCode(f.Server.CreatePairingCode(), out var c) ? c : throw new InvalidOperationException();

        var result = await new PairingClient().PairAsync(f.Server.BaseUrl, code, "not a valid id!", "PC");

        Assert.Equal(PairingOutcome.ServerError, result.Outcome);
        Assert.Contains("device_id", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnencryptedWebSocketUrlForARemoteHostIsIgnored()
    {
        // A server behind a TLS-terminating proxy without PAPERLESS_URL announces ws://.
        await using var f = await EngineFixture.StartAsync(
            o => o.AnnouncedWebSocketUrl = new Uri("ws://paperless.example.com/ws/sources/agent/"),
            paired: false);
        var code = PairingLink.TryNormalizeCode(f.Server.CreatePairingCode(), out var c) ? c : throw new InvalidOperationException();

        var result = await f.Engine.PairAsync(f.Server.BaseUrl, code);

        Assert.True(result.Succeeded, result.Detail);
        Assert.Null(result.WebSocketUrl);
        Assert.Null(f.Engine.Settings.WebSocketUrl);
        Assert.Equal(f.Server.WebSocketUrl, f.Engine.Settings.ResolveWebSocketUrl());
        await f.ConnectedAsync();
    }

    [Fact]
    public async Task MalformedCodeIsRejectedLocally()
    {
        await using var f = await EngineFixture.StartAsync(paired: false);
        Assert.Equal(PairingOutcome.InvalidCode, (await f.Engine.PairAsync(f.Server.BaseUrl, "ABC")).Outcome);
        Assert.Empty(f.Server.PairingRequests);
    }

    [Fact]
    public async Task UnreachableServerIsReported()
    {
        await using var f = await EngineFixture.StartAsync(paired: false);
        var result = await f.Engine.PairAsync(new Uri("http://localhost:1/"), "ABCD-EFGH");
        Assert.Equal(PairingOutcome.Unreachable, result.Outcome);
    }

    [Fact]
    public async Task PlainHttpToRemoteHostsIsRefused()
    {
        var result = await new PairingClient().PairAsync(new Uri("http://paperless.example.com/"), "ABCDEFGH", "d-1", "PC");
        Assert.Equal(PairingOutcome.InsecureUrl, result.Outcome);
    }

    [Fact]
    public async Task UnpairDeletesTokenAndDisconnects()
    {
        await using var f = await EngineFixture.StartAsync();
        await f.ConnectedAsync();

        await f.Engine.UnpairAsync();

        await EngineFixture.WaitUntilAsync(() => f.Engine.Client.Status.State == ConnectionState.PairingRequired);
        Assert.False(File.Exists(f.Paths.TokenFile));
    }

    [Fact]
    public async Task TlsWithUntrustedCertificateFailsWithoutCustomCa()
    {
        using var certs = new TestCertificates();
        await using var f = await EngineFixture.StartAsync(o => o.Certificate = certs.Server);

        await EngineFixture.WaitUntilAsync(() => f.Engine.Client.Status is { State: ConnectionState.Offline, LastError: not null });
        Assert.Equal(0, f.Server.CompletedHandshakes);
    }

    [Fact]
    public async Task TlsWithPinnedCustomCaConnects()
    {
        using var certs = new TestCertificates();
        await using var f = await EngineFixture.StartAsync(
            o => o.Certificate = certs.Server,
            beforeStart: fx =>
            {
                var store = new SettingsStore(fx.Paths);
                var settings = store.Load().Settings;
                store.Save(settings with { CustomCaFile = certs.WriteCaPem(Path.Combine(fx.DataDirectory, "ca.pem")) });
            });

        await f.ConnectedAsync();
        Assert.Equal("wss", f.Engine.GetTarget()!.WebSocketUrl.Scheme);
    }

    [Fact]
    public async Task PinnedCaDoesNotAcceptAWrongHostName()
    {
        using var certs = new TestCertificates("other.example.com");
        await using var f = await EngineFixture.StartAsync(
            o => o.Certificate = certs.Server,
            beforeStart: fx =>
            {
                var store = new SettingsStore(fx.Paths);
                store.Save(store.Load().Settings with { CustomCaFile = certs.WriteCaPem(Path.Combine(fx.DataDirectory, "ca.pem")) });
            });

        await EngineFixture.WaitUntilAsync(() => f.Engine.Client.Status is { State: ConnectionState.Offline, LastError: not null });
        Assert.Equal(0, f.Server.CompletedHandshakes);
    }

    [Fact]
    public async Task PairingOverTlsWithPinnedCa()
    {
        using var certs = new TestCertificates();
        await using var f = await EngineFixture.StartAsync(
            o => o.Certificate = certs.Server,
            beforeStart: fx =>
            {
                var store = new SettingsStore(fx.Paths);
                store.Save(store.Load().Settings with { CustomCaFile = certs.WriteCaPem(Path.Combine(fx.DataDirectory, "ca.pem")) });
            },
            paired: false);

        var result = await f.Engine.PairAsync(f.Server.BaseUrl, f.Server.CreatePairingCode());

        Assert.True(result.Succeeded, result.Detail);
        await f.ConnectedAsync();
    }

    [Fact]
    public async Task PairingOverTlsWithoutTrustIsATlsError()
    {
        using var certs = new TestCertificates();
        await using var server = await MockPaperlessServer.StartAsync(new MockServerOptions { Certificate = certs.Server });

        var result = await new PairingClient().PairAsync(server.BaseUrl, "ABCDEFGH", "d-1", "PC");

        Assert.Equal(PairingOutcome.TlsError, result.Outcome);
    }
}
