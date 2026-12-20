using System.Text;
using PaperlessAgent.Core.Paths;

namespace PaperlessAgent.Tests.Paths;

/// <summary>Randomized inputs must never resolve outside the share root.</summary>
public class PathFuzzTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "fuzz-root", "share");

    private static readonly string[] Fragments =
    [
        "..", ".", "/", "\\", ":", "::$DATA", "CON", "nul", "COM1", "LPT¹", "a", "Ünï", "日本語", "e\u0301",
        "\u0000", "\u202E", " ", "...", "%2e%2e", "~", "file.pdf", "$MFT", "\uFF0E\uFF0E", "\u2215", "C:", "\\\\?\\",
        "dir", new string('x', 300),
    ];

    [Fact]
    public void RandomPathsNeverEscapeTheRoot()
    {
        var random = new Random(4711);
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Root));
        for (var i = 0; i < 20_000; i++)
        {
            var sb = new StringBuilder("/");
            var parts = random.Next(1, 8);
            for (var p = 0; p < parts; p++)
            {
                sb.Append(Fragments[random.Next(Fragments.Length)]);
                if (random.Next(3) == 0)
                {
                    sb.Append('/');
                }
            }

            var input = sb.ToString();
            if (SharePath.TryResolve(Root, input, out var native) == PathRejection.None)
            {
                var full = Path.GetFullPath(native);
                Assert.StartsWith(fullRoot + Path.DirectorySeparatorChar, full, StringComparison.Ordinal);
                Assert.DoesNotContain("..", full[fullRoot.Length..].Split(Path.DirectorySeparatorChar));
                Assert.False(full[2..].Contains(':', StringComparison.Ordinal), $"ADS or drive in {full} from {input}");
            }
        }
    }

    [Fact]
    public void LongPathsInsideTheRootAreAllowed()
    {
        var path = "/" + string.Join('/', Enumerable.Repeat(new string('a', 200), 5));
        Assert.Equal(PathRejection.None, SharePath.TryResolve(Root, path, out var native));
        Assert.True(native.Length > 1000);
    }

    [Theory]
    [InlineData("/\uFF0E\uFF0E/secret")]
    [InlineData("/\u2215etc\u2215passwd")]
    [InlineData("/%2e%2e/secret")]
    public void LookalikesStayInsideTheRoot(string path)
    {
        if (SharePath.TryResolve(Root, path, out var native) == PathRejection.None)
        {
            Assert.StartsWith(Path.GetFullPath(Root) + Path.DirectorySeparatorChar, native, StringComparison.Ordinal);
        }
    }
}
