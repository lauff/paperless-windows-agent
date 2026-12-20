using PaperlessAgent.Core.Pairing;

namespace PaperlessAgent.Tests.Protocol;

public class PairingLinkTests
{
    [Theory]
    [InlineData("https://paperless.example.com/#pair=ABCD-EFGH", "https://paperless.example.com/", "ABCDEFGH")]
    [InlineData("  https://paperless.example.com/paperless#pair=abcd-efgh  ", "https://paperless.example.com/paperless/", "ABCDEFGH")]
    [InlineData("https://p.example.com:8443/?x=1#pair=ABCD EFGH", "https://p.example.com:8443/", "ABCDEFGH")]
    [InlineData("paperless.example.com#pair=0O1I-L234", "https://paperless.example.com/", "00111234")]
    public void ParsesCombinedLink(string text, string url, string code)
    {
        Assert.True(PairingLink.TryParse(text, out var parsedUrl, out var parsedCode));
        Assert.Equal(new Uri(url), parsedUrl);
        Assert.Equal(code, parsedCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://paperless.example.com/")]
    [InlineData("https://paperless.example.com/#pair=ABC")]
    [InlineData("https://paperless.example.com/#pair=ABCD-EFGHI")]
    [InlineData("https://paperless.example.com/#pair=ABCD-EFGU")]
    [InlineData("ftp://paperless.example.com/#pair=ABCD-EFGH")]
    [InlineData("#pair=ABCD-EFGH")]
    public void RejectsInvalidLinks(string? text) => Assert.False(PairingLink.TryParse(text, out _, out _));

    [Fact]
    public void FormatsCode() => Assert.Equal("ABCD-EFGH", PairingLink.Format("ABCDEFGH"));
}
