using System.Net;
using System.Text.Json;
using PaperlessAgent.Core.Updates;

namespace PaperlessAgent.Tests.Updates;

public sealed class GitHubReleaseFeedTests
{
    private static string Release(string tag = "v1.2.3", bool draft = false, bool pre = false, params (string Name, string Url)[] assets) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["tag_name"] = tag,
            ["draft"] = draft,
            ["prerelease"] = pre,
            ["assets"] = assets.Select(a => new Dictionary<string, string> { ["name"] = a.Name, ["browser_download_url"] = a.Url }).ToArray(),
        });

    private static readonly (string, string)[] GoodAssets =
    [
        ("PaperlessAgent-1.2.3-x64.msi", "https://github.com/x/releases/download/v1.2.3/PaperlessAgent-1.2.3-x64.msi"),
        ("SHA256SUMS.txt", "https://github.com/x/releases/download/v1.2.3/SHA256SUMS.txt"),
        ("winget-manifests-1.2.3.zip", "https://github.com/x/releases/download/v1.2.3/winget-manifests-1.2.3.zip"),
    ];

    private static ReleaseInfo? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return GitHubReleaseFeed.Parse(doc.RootElement);
    }

    [Fact]
    public void ParsesAStableReleaseWithSignedMsiAndChecksums()
    {
        var release = Parse(Release(assets: GoodAssets))!;
        Assert.Equal(AgentVersion.Parse("1.2.3"), release.Version);
        Assert.Equal("v1.2.3", release.Tag);
        Assert.Equal("PaperlessAgent-1.2.3-x64.msi", release.MsiName);
        Assert.EndsWith("/PaperlessAgent-1.2.3-x64.msi", release.MsiUrl.AbsolutePath, StringComparison.Ordinal);
        Assert.EndsWith("/SHA256SUMS.txt", release.ChecksumsUrl.AbsolutePath, StringComparison.Ordinal);
    }

    [Fact]
    public void UnsignedBuildsAreNeverOffered() =>
        Assert.Null(Parse(Release(assets:
        [
            ("PaperlessAgent-1.2.3-x64-unsigned.msi", "https://github.com/x/PaperlessAgent-1.2.3-x64-unsigned.msi"),
            ("SHA256SUMS.txt", "https://github.com/x/SHA256SUMS.txt"),
        ])));

    [Fact]
    public void DraftsAndPreReleasesAreIgnored()
    {
        Assert.Null(Parse(Release(draft: true, assets: GoodAssets)));
        Assert.Null(Parse(Release(pre: true, assets: GoodAssets)));
        Assert.Null(Parse(Release(tag: "v1.2.3-rc.1", assets: GoodAssets)));
        Assert.Null(Parse(Release(tag: "latest", assets: GoodAssets)));
    }

    [Fact]
    public void NonHttpsAssetsAndMissingChecksumsAreIgnored()
    {
        Assert.Null(Parse(Release(assets: [("PaperlessAgent-1.2.3-x64.msi", "http://github.com/x/PaperlessAgent-1.2.3-x64.msi"), ("SHA256SUMS.txt", "https://github.com/x/SHA256SUMS.txt")])));
        Assert.Null(Parse(Release(assets: [("PaperlessAgent-1.2.3-x64.msi", "https://github.com/x/PaperlessAgent-1.2.3-x64.msi")])));
        Assert.Null(Parse(Release(assets: [("PaperlessAgent-1.2.4-x64.msi", "https://github.com/x/a.msi"), ("SHA256SUMS.txt", "https://github.com/x/SHA256SUMS.txt")])));
    }

    [Fact]
    public void FindsChecksumsInSha256SumFormat()
    {
        var a = new string('a', 64);
        var b = new string('B', 64);
        var text = $"{a}  PaperlessAgent-1.2.3-x64.msi\r\n{b} *winget.zip\nshort  other.msi\n";
        Assert.Equal(a, GitHubReleaseFeed.FindChecksum(text, "PaperlessAgent-1.2.3-x64.msi"));
        Assert.Equal(new string('b', 64), GitHubReleaseFeed.FindChecksum(text, "winget.zip"));
        Assert.Null(GitHubReleaseFeed.FindChecksum(text, "other.msi"));
        Assert.Null(GitHubReleaseFeed.FindChecksum(text, "PaperlessAgent-1.2.3-x64.ms"));
        Assert.Null(GitHubReleaseFeed.FindChecksum(new string('g', 64) + "  x.msi", "x.msi"));
    }

    [Fact]
    public async Task ReadsTheLatestReleaseFromTheApi()
    {
        var http = new FakeHttpHandler();
        http.Serve("https://api.github.com/repos/owner/repo/releases/latest", Release(assets: GoodAssets));
        var feed = new GitHubReleaseFeed(new HttpClient(http), "owner/repo");
        var release = await feed.GetLatestAsync(CancellationToken.None);
        Assert.Equal("v1.2.3", release!.Tag);
    }

    [Fact]
    public async Task NoReleaseYetIsNull()
    {
        var feed = new GitHubReleaseFeed(new HttpClient(new FakeHttpHandler()), "owner/repo");
        Assert.Null(await feed.GetLatestAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ServerErrorsSurface()
    {
        var http = new FakeHttpHandler();
        http.Routes["https://api.github.com/repos/owner/repo/releases/latest"] = () => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        var feed = new GitHubReleaseFeed(new HttpClient(http), "owner/repo");
        await Assert.ThrowsAsync<HttpRequestException>(() => feed.GetLatestAsync(CancellationToken.None));
    }
}
