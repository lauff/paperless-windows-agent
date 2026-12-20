using System.Diagnostics;
using System.Runtime.Versioning;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Handlers;
using PaperlessAgent.Core.Platform;
using PaperlessAgent.MockServer;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Handlers;

/// <summary>Bandwidth limits (metered connections) and resume from sleep.</summary>
public sealed class ResourceBehaviorTests
{
    [Theory]
    [InlineData(0, 1024, false, 0)]
    [InlineData(0, 1024, true, 1024 * 1024)]
    [InlineData(512, 1024, true, 512 * 1024)]
    [InlineData(2048, 1024, true, 1024 * 1024)]
    [InlineData(2048, 1024, false, 2048 * 1024)]
    [InlineData(0, 0, true, 0)]
    public void EffectiveLimitIsTheStricterOne(int limit, int meteredLimit, bool metered, long expected)
    {
        var settings = new AgentSettings { BandwidthLimitKbps = limit, MeteredBandwidthLimitKbps = meteredLimit };
        Assert.Equal(expected, settings.EffectiveBytesPerSecond(metered));
    }

    [Fact]
    public void MeteredDefaultIsOneMebibytePerSecond() =>
        Assert.Equal(1024, new AgentSettings().MeteredBandwidthLimitKbps);

    [Theory]
    [InlineData(0x1u, false)] // unrestricted
    [InlineData(0x2u, true)] // fixed
    [InlineData(0x4u, true)] // variable
    [InlineData(0x1u | 0x40000u, true)] // roaming
    [InlineData(0x1u | 0x10000u, true)] // over data limit
    [InlineData(0x1u | 0x20000u, false)] // congested only
    [InlineData(0x0u, false)] // unknown
    public void ConnectionCostMapsToMetered(uint cost, bool metered) =>
        Assert.Equal(metered, WindowsMeteredNetworkCost(cost));

    private static bool WindowsMeteredNetworkCost(uint cost) =>
#pragma warning disable CA1416 // Pure bit mapping, no Windows API involved.
        WindowsMeteredNetwork.IsMeteredCost(cost);
#pragma warning restore CA1416

    [WindowsFact]
    public void ConnectionCostCanBeReadOnWindows()
    {
#pragma warning disable CA1416
        var cost = WindowsMeteredNetwork.ReadCost(out var hresult, out var step);
        if (IsWindowsServer())
        {
            // INetworkCostManager is documented for Windows 8+ clients only ("server: none
            // supported"); Windows Server (the CI runner) refuses the interface. The agent then
            // must treat the connection as not metered.
            Assert.True(
                cost is not null || (step == "QueryInterface(INetworkCostManager)" && hresult == unchecked((int)0x80004002)),
                $"Unexpected failure in {step}: 0x{hresult:X8}");
            if (cost is null)
            {
                Assert.False(new WindowsMeteredNetwork().IsMetered);
            }

            return;
        }

        Assert.True(cost is not null, $"Reading the connection cost failed in {step}: 0x{hresult:X8}");
        _ = new WindowsMeteredNetwork().IsMetered;
#pragma warning restore CA1416
    }

    [SupportedOSPlatform("windows")]
    private static bool IsWindowsServer()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        return key?.GetValue("InstallationType") is string type && type.StartsWith("Server", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnlimitedDoesNotWait()
    {
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 100; i++)
        {
            await BandwidthLimiter.Unlimited.WaitAsync(1024 * 1024, CancellationToken.None);
        }

        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(200));
    }

    [Fact]
    public async Task LimiterSpacesDataByRateAndFollowsRateChanges()
    {
        long rate = 100 * 1024;
        var limiter = new BandwidthLimiter(() => rate);
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 6; i++)
        {
            await limiter.WaitAsync(20 * 1024, CancellationToken.None);
        }

        // 6 × 20 KiB at 100 KiB/s: the first is free, the rest take ≥ 1 s.
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(900), $"took {watch.Elapsed}");

        rate = 0;
        watch.Restart();
        await limiter.WaitAsync(10 * 1024 * 1024, CancellationToken.None);
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(200));
    }

    [Fact]
    public async Task LimiterWaitCanBeCancelled()
    {
        var limiter = new BandwidthLimiter(() => 1024);
        await limiter.WaitAsync(1024, CancellationToken.None);
        using var cts = new CancellationTokenSource(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => limiter.WaitAsync(1024 * 1024, cts.Token));
    }

    private static Task<EngineFixture> StartAsync(bool metered, int meteredLimitKbps, bool watch = true, Action<EngineFixture>? beforeStart = null) =>
        EngineFixture.StartAsync(
            watch: watch,
            beforeStart: fx =>
            {
                var store = new SettingsStore(fx.Paths);
                store.Save(store.Load().Settings with { MeteredBandwidthLimitKbps = meteredLimitKbps });
                beforeStart?.Invoke(fx);
            },
            configureEngine: o => o with { MeteredNetwork = new FixedMetered(metered) });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DownloadsAreThrottledOnlyOnMeteredConnections(bool metered)
    {
        var data = new byte[768 * 1024];
        Random.Shared.NextBytes(data);
        await using var f = await StartAsync(metered, meteredLimitKbps: 256, beforeStart: fx =>
        {
            Directory.CreateDirectory(fx.ShareRoot);
            File.WriteAllBytes(Path.Combine(fx.ShareRoot, "big.pdf"), data);
        });
        var c = await f.ConnectedAsync();

        var watch = Stopwatch.StartNew();
        var result = await c.DownloadAsync(f.ShareId, "/big.pdf");
        watch.Stop();

        Assert.Equal(data, result.Data);
        if (metered)
        {
            // 768 KiB at 256 KiB/s: the first chunk is free, the rest take ≥ 2 s.
            Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(1.8), $"took {watch.Elapsed}");
        }
        else
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1.5), $"took {watch.Elapsed}");
        }
    }

    [Fact]
    public async Task UploadsAreThrottledByDelayingCredit()
    {
        await using var f = await StartAsync(metered: true, meteredLimitKbps: 512);
        var target = Path.Combine(f.DataDirectory, "Uploads");
        Directory.CreateDirectory(target);
        await f.Engine.SetUploadTargetAsync(target);
        var c = await f.ConnectedAsync();
        var data = new byte[2 * 1024 * 1024];
        Random.Shared.NextBytes(data);

        var watch = Stopwatch.StartNew();
        var outcome = await c.UploadAsync("/", "big.pdf", data);
        watch.Stop();

        Assert.Null(outcome.Error);
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(target, "big.pdf")));
        // 2 MiB at 512 KiB/s ≈ 4 s; allow for the free first chunk.
        Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(3), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task ResumeRescansSharesAndReconnects()
    {
        await using var f = await StartAsync(metered: false, meteredLimitKbps: 0, watch: false);
        var c = await f.ConnectedAsync();
        await EngineFixture.WaitUntilAsync(() => f.Engine.GetStatus().Shares[0].IndexState == Core.Indexing.ShareIndexState.Ready);
        f.Write("/missed-while-asleep.pdf", "zzz");
        Assert.Equal(0, f.Engine.GetStatus().Shares[0].Files);

        var reconnected = f.Server.WaitForConnectionAsync();
        c.Abort();
        f.Engine.NotifyResumed();

        await EngineFixture.WaitUntilAsync(() => f.Engine.GetStatus().Shares[0].Files == 1, because: "resume did not rescan");
        await reconnected.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class FixedMetered(bool metered) : IMeteredNetwork
    {
        public bool IsMetered => metered;
    }
}
