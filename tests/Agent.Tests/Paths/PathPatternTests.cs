using PaperlessAgent.Core.Paths;

namespace PaperlessAgent.Tests.Paths;

public class PathPatternTests
{
    [Theory]
    [InlineData("**/*.mp4", "/a.mp4", true)]
    [InlineData("**/*.mp4", "/Videos/2024/clip.MP4", true)]
    [InlineData("**/*.mp4", "/clip.mp4.pdf", false)]
    [InlineData("*.mp4", "/deep/down/clip.mp4", true)]
    [InlineData("/Photos/**", "/Photos/a.jpg", true)]
    [InlineData("/Photos/**", "/Photos/2024/a.jpg", true)]
    [InlineData("/Photos/**", "/Documents/Photos/a.jpg", false)]
    [InlineData("/Photos/**", "/PhotosOld/a.jpg", false)]
    [InlineData("/Scans/*.pdf", "/Scans/a.pdf", true)]
    [InlineData("/Scans/*.pdf", "/Scans/sub/a.pdf", false)]
    [InlineData("/a?c.pdf", "/abc.pdf", true)]
    [InlineData("/a?c.pdf", "/a/c.pdf", false)]
    [InlineData("/a+b (1).pdf", "/a+b (1).pdf", true)]
    [InlineData("/**/tmp/*", "/x/tmp/y", true)]
    [InlineData("/**/tmp/*", "/tmp/y", true)]
    public void Matches(string pattern, string path, bool expected) =>
        Assert.Equal(expected, new PathPattern(pattern).IsMatch(path));

    [Fact]
    public void AnyMatch()
    {
        var patterns = new[] { new PathPattern("**/*.mp4"), new PathPattern("/Photos/**") };
        Assert.True(PathPattern.AnyMatch(patterns, "/Photos/x.png"));
        Assert.False(PathPattern.AnyMatch(patterns, "/Docs/x.pdf"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void RejectsEmpty(string pattern) => Assert.ThrowsAny<ArgumentException>(() => new PathPattern(pattern));
}
