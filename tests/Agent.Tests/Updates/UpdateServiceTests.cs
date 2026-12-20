using System.Net;
using PaperlessAgent.Core.Updates;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Updates;

public sealed class UpdateServiceTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    private string UpdateDir => _dir.Combine("updates");

    private UpdateService Service(UpdateScenario s, string current = "1.0.0", bool auto = true, Func<bool>? idle = null) =>
        new(s.Options(current), UpdateDir, () => auto, idle ?? (() => true));

    private string[] UpdateFiles() => Directory.Exists(UpdateDir) ? Directory.GetFiles(UpdateDir).Select(f => Path.GetFileName(f)).ToArray() : [];

    [Fact]
    public async Task SameVersionIsUpToDate()
    {
        var s = new UpdateScenario();
        await using var service = Service(s, current: "9.9.9");
        var state = await service.CheckNowAsync();
        Assert.Equal(UpdatePhase.UpToDate, state.Phase);
        Assert.NotNull(state.CheckedAt);
        Assert.Empty(s.Http.Requests);
        Assert.Empty(s.Installer.Installs);
    }

    [Fact]
    public async Task NoReleaseIsUpToDate()
    {
        var s = new UpdateScenario();
        s.Feed.Release = null;
        await using var service = Service(s);
        Assert.Equal(UpdatePhase.UpToDate, (await service.CheckNowAsync()).Phase);
    }

    [Fact]
    public async Task NewerReleaseIsDownloadedVerifiedAndInstalled()
    {
        var s = new UpdateScenario();
        await using var service = Service(s);
        var phases = new List<UpdatePhase>();
        service.StateChanged += () => phases.Add(service.State.Phase);

        var state = await service.CheckNowAsync();

        Assert.Equal(new UpdateState(UpdatePhase.Installing, "9.9.9", null, state.CheckedAt), state);
        Assert.Equal([UpdatePhase.Checking, UpdatePhase.Downloading, UpdatePhase.WaitingForIdle, UpdatePhase.Installing], phases);
        var install = Assert.Single(s.Installer.Installs);
        Assert.Equal(Path.Combine(UpdateDir, "PaperlessAgent-9.9.9-x64.msi"), install.Package);
        Assert.Equal(s.Package, install.Content);
        Assert.StartsWith(UpdateDir, install.Log, StringComparison.Ordinal);
        Assert.Equal([install.Package], s.Verifier.Verified);
        Assert.Equal(["PaperlessAgent-9.9.9-x64.msi"], UpdateFiles());
    }

    [Fact]
    public async Task AutoUpdateOffOnlyAnnounces()
    {
        var s = new UpdateScenario();
        await using var service = Service(s, auto: false);
        var state = await service.CheckNowAsync();
        Assert.Equal(UpdatePhase.Available, state.Phase);
        Assert.Equal("9.9.9", state.Version);
        Assert.Null(state.Error);
        Assert.Empty(s.Http.Requests);
        Assert.Empty(s.Installer.Installs);
    }

    [Fact]
    public async Task UnsignedInstallationOnlyAnnounces()
    {
        var s = new UpdateScenario { Verifier = new FakeVerifier { CanVerify = false, CannotVerifyReason = "not signed" } };
        await using var service = Service(s);
        var state = await service.CheckNowAsync();
        Assert.Equal(UpdatePhase.Available, state.Phase);
        Assert.Equal("not signed", state.Error);
        Assert.Empty(s.Http.Requests);
        Assert.Empty(s.Installer.Installs);
    }

    [Fact]
    public async Task TamperedPackageIsRefusedAndDeleted()
    {
        var s = new UpdateScenario();
        var tampered = s.Package.ToArray();
        tampered[1000] ^= 0xFF;
        s.Http.Serve(UpdateScenario.MsiUrl, tampered);
        await using var service = Service(s);

        var state = await service.CheckNowAsync();

        Assert.Equal(UpdatePhase.Failed, state.Phase);
        Assert.Contains("SHA-256", state.Error, StringComparison.Ordinal);
        Assert.Empty(s.Installer.Installs);
        Assert.Empty(s.Verifier.Verified);
        Assert.Empty(UpdateFiles());
    }

    [Fact]
    public async Task BadSignatureIsRefusedAndDeleted()
    {
        var s = new UpdateScenario { Verifier = new FakeVerifier { Verdict = _ => PackageVerification.Refused("signed by 'CN=Mallory'") } };
        await using var service = Service(s);

        var state = await service.CheckNowAsync();

        Assert.Equal(UpdatePhase.Failed, state.Phase);
        Assert.Contains("Mallory", state.Error, StringComparison.Ordinal);
        Assert.Empty(s.Installer.Installs);
        Assert.Empty(UpdateFiles());
    }

    [Fact]
    public async Task PackageMissingFromChecksumsIsRefused()
    {
        var s = new UpdateScenario();
        s.Http.Serve(UpdateScenario.SumsUrl, new string('a', 64) + "  other.msi\n");
        await using var service = Service(s);
        var state = await service.CheckNowAsync();
        Assert.Equal(UpdatePhase.Failed, state.Phase);
        Assert.Contains("not listed", state.Error, StringComparison.Ordinal);
        Assert.Empty(s.Installer.Installs);
    }

    [Fact]
    public async Task OversizedPackageIsRefused()
    {
        var s = new UpdateScenario();
        await using var service = new UpdateService(s.Options() with { MaxPackageBytes = 1000 }, UpdateDir, () => true, () => true);
        var state = await service.CheckNowAsync();
        Assert.Equal(UpdatePhase.Failed, state.Phase);
        Assert.Contains("too large", state.Error, StringComparison.Ordinal);
        Assert.Empty(UpdateFiles());
    }

    [Fact]
    public async Task DownloadErrorsFailTheCheck()
    {
        var s = new UpdateScenario();
        s.Http.Routes[UpdateScenario.MsiUrl] = () => new HttpResponseMessage(HttpStatusCode.BadGateway);
        await using var service = Service(s);
        var state = await service.CheckNowAsync();
        Assert.Equal(UpdatePhase.Failed, state.Phase);
        Assert.Equal("9.9.9", state.Version);
        Assert.Empty(s.Installer.Installs);
    }

    [Fact]
    public async Task InstallWaitsUntilNoTransferRuns()
    {
        var s = new UpdateScenario();
        var busy = true;
        await using var service = Service(s, idle: () => !busy);

        var run = service.CheckNowAsync();
        await EngineFixture.WaitUntilAsync(() => service.State.Phase == UpdatePhase.WaitingForIdle);
        await Task.Delay(200);
        Assert.Empty(s.Installer.Installs);

        busy = false;
        var state = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(UpdatePhase.Installing, state.Phase);
        Assert.Single(s.Installer.Installs);
    }

    [Fact]
    public async Task RequestCheckRunsTheLoopImmediately()
    {
        var s = new UpdateScenario();
        await using var service = Service(s, auto: false);
        service.Start();
        await Task.Delay(100);
        Assert.Equal(0, s.Feed.Calls);

        service.RequestCheck();
        await EngineFixture.WaitUntilAsync(() => service.State.Phase == UpdatePhase.Available);
        Assert.Equal(1, s.Feed.Calls);
    }

    [Fact]
    public async Task StartRemovesLeftoversOfEarlierDownloads()
    {
        Directory.CreateDirectory(UpdateDir);
        var partial = Path.Combine(UpdateDir, "PaperlessAgent-1.0.0-x64.msi.partial");
        var old = Path.Combine(UpdateDir, "PaperlessAgent-0.9.0-x64.msi");
        var recent = Path.Combine(UpdateDir, "install-9.9.9.log");
        File.WriteAllText(partial, "x");
        File.WriteAllText(old, "x");
        File.WriteAllText(recent, "x");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-8));

        var s = new UpdateScenario();
        await using var service = Service(s);
        service.Start();

        Assert.Equal(["install-9.9.9.log"], UpdateFiles());
    }

    public void Dispose() => _dir.Dispose();
}
