using System.Net;
using System.Security.Cryptography;
using PaperlessAgent.Core.Updates;

namespace PaperlessAgent.Tests.Updates;

/// <summary>Serves fixed responses by URL; counts requests.</summary>
internal sealed class FakeHttpHandler : HttpMessageHandler
{
    public Dictionary<string, Func<HttpResponseMessage>> Routes { get; } = new(StringComparer.Ordinal);

    public List<string> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        lock (Requests)
        {
            Requests.Add(url);
        }

        return Task.FromResult(Routes.TryGetValue(url, out var respond) ? respond() : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    public void Serve(string url, byte[] content) => Routes[url] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };

    public void Serve(string url, string content) => Serve(url, System.Text.Encoding.UTF8.GetBytes(content));
}

internal sealed class FakeFeed(ReleaseInfo? release) : IReleaseFeed
{
    public int Calls { get; private set; }

    public ReleaseInfo? Release { get; set; } = release;

    public Task<ReleaseInfo?> GetLatestAsync(CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(Release);
    }
}

internal sealed class FakeVerifier : IPackageVerifier
{
    public bool CanVerify { get; init; } = true;

    public string? CannotVerifyReason { get; init; }

    public Func<string, PackageVerification> Verdict { get; init; } = _ => PackageVerification.Ok;

    public List<string> Verified { get; } = [];

    public PackageVerification Verify(string packagePath)
    {
        Verified.Add(packagePath);
        return Verdict(packagePath);
    }
}

internal sealed class FakeInstaller : IUpdateInstaller
{
    public List<(string Package, string Log, byte[] Content)> Installs { get; } = [];

    public void Install(string packagePath, string logPath) => Installs.Add((packagePath, logPath, File.ReadAllBytes(packagePath)));
}

/// <summary>A release 9.9.9 with a package and matching checksums served by <see cref="Http"/>.</summary>
internal sealed class UpdateScenario
{
    public const string MsiUrl = "https://example.test/PaperlessAgent-9.9.9-x64.msi";
    public const string SumsUrl = "https://example.test/SHA256SUMS.txt";

    public UpdateScenario()
    {
        Release = new ReleaseInfo(AgentVersion.Parse("9.9.9"), "v9.9.9", "PaperlessAgent-9.9.9-x64.msi", new Uri(MsiUrl), new Uri(SumsUrl));
        Http.Serve(MsiUrl, Package);
        Http.Serve(SumsUrl, $"{Convert.ToHexStringLower(SHA256.HashData(Package))}  PaperlessAgent-9.9.9-x64.msi\n");
        Feed = new FakeFeed(Release);
    }

    public byte[] Package { get; } = RandomNumberGenerator.GetBytes(300_000);

    public ReleaseInfo Release { get; }

    public FakeHttpHandler Http { get; } = new();

    public FakeFeed Feed { get; }

    public FakeVerifier Verifier { get; set; } = new();

    public FakeInstaller Installer { get; } = new();

    public UpdateOptions Options(string current = "1.0.0") => new()
    {
        Feed = Feed,
        Verifier = Verifier,
        Installer = Installer,
        Http = new HttpClient(Http),
        CurrentVersion = current,
        FirstCheckDelay = TimeSpan.FromHours(1),
        IdlePollInterval = TimeSpan.FromMilliseconds(20),
    };
}
