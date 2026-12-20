using System.Text;
using PaperlessAgent.Core.Paths;

namespace PaperlessAgent.Tests.Paths;

public class SharePathTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "share-root");

    [Fact]
    public void ToProtocolUsesForwardSlashesAndLeadingSlash()
    {
        var full = Path.Combine(Root, "Finance", "2024", "invoice.pdf");
        Assert.Equal("/Finance/2024/invoice.pdf", SharePath.ToProtocol(Root, full));
        Assert.Equal("/", SharePath.ToProtocol(Root, Root));
    }

    [Fact]
    public void ToProtocolNormalizesToNfc()
    {
        var nfd = "Re\u0301sume\u0301.pdf"; // e + combining acute
        var protocol = SharePath.ToProtocol(Root, Path.Combine(Root, nfd));
        Assert.Equal("/" + nfd.Normalize(NormalizationForm.FormC), protocol);
        Assert.True(protocol.IsNormalized(NormalizationForm.FormC));
    }

    [Theory]
    [InlineData("/a//b/", "/a/b")]
    [InlineData("a/b", "/a/b")]
    [InlineData("/", "/")]
    public void Normalize(string input, string expected) => Assert.Equal(expected, SharePath.Normalize(input));

    [Fact]
    public void KeyIsUpperCaseOnlyWhenCaseInsensitive()
    {
        Assert.Equal("/ÄBC.PDF", SharePath.Key("/äbc.pdf", caseInsensitive: true));
        Assert.Equal("/äbc.pdf", SharePath.Key("/äbc.pdf", caseInsensitive: false));
    }

    [Theory]
    [InlineData("/Docs/a.pdf", "/Docs", true)]
    [InlineData("/Docs", "/Docs", true)]
    [InlineData("/Docs2/a.pdf", "/Docs", false)]
    [InlineData("/x", "/", true)]
    public void IsAtOrBelow(string path, string folder, bool expected) =>
        Assert.Equal(expected, SharePath.IsAtOrBelow(path, folder));

    [Fact]
    public void ResolvesValidPathInsideRoot()
    {
        Assert.Equal(PathRejection.None, SharePath.TryResolve(Root, "/Finance/2024/Rechnung März.pdf", out var native));
        Assert.Equal(Path.Combine(Path.GetFullPath(Root), "Finance", "2024", "Rechnung März.pdf"), native);
    }

    [Theory]
    [InlineData(null, PathRejection.Empty)]
    [InlineData("", PathRejection.Empty)]
    [InlineData("/", PathRejection.Empty)]
    [InlineData("a.pdf", PathRejection.NotRooted)]
    [InlineData("/../secret", PathRejection.Traversal)]
    [InlineData("/a/../../secret", PathRejection.Traversal)]
    [InlineData("/a/./b", PathRejection.Traversal)]
    [InlineData("/file.pdf:stream", PathRejection.AlternateDataStream)]
    [InlineData("/file.pdf::$DATA", PathRejection.AlternateDataStream)]
    [InlineData("/C:/Windows", PathRejection.AlternateDataStream)]
    [InlineData("/CON", PathRejection.DeviceName)]
    [InlineData("/dir/nul.txt", PathRejection.DeviceName)]
    [InlineData("/com1", PathRejection.DeviceName)]
    [InlineData("/LPT9.pdf", PathRejection.DeviceName)]
    [InlineData("/a\\..\\b", PathRejection.InvalidCharacter)]
    [InlineData("/a*b", PathRejection.InvalidCharacter)]
    [InlineData("/a\u0000b", PathRejection.InvalidCharacter)]
    [InlineData("/a\nb", PathRejection.InvalidCharacter)]
    [InlineData("/name.", PathRejection.TrailingDotOrSpace)]
    [InlineData("/name ", PathRejection.TrailingDotOrSpace)]
    public void RejectsDangerousPaths(string? path, PathRejection expected) =>
        Assert.Equal(expected, SharePath.TryResolve(Root, path, out _));

    [Theory]
    [InlineData("/CONSOLE.pdf")]
    [InlineData("/com10")]
    [InlineData("/.hidden")]
    [InlineData("/...a")]
    public void AllowsNamesThatOnlyLookSuspicious(string path) =>
        Assert.Equal(PathRejection.None, SharePath.TryResolve(Root, path, out _));
}
