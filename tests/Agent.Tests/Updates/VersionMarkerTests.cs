using PaperlessAgent.Host.Presentation;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Updates;

public sealed class VersionMarkerTests
{
    [Fact]
    public void ReportsThePreviousVersionOnceAfterAnUpdate()
    {
        using var dir = new TempDirectory();
        var marker = dir.Combine("data", "last-version.txt");

        Assert.Null(VersionMarker.RecordAndGetPrevious(marker, "1.0.0")); // first run
        Assert.Null(VersionMarker.RecordAndGetPrevious(marker, "1.0.0")); // restart
        Assert.Equal("1.0.0", VersionMarker.RecordAndGetPrevious(marker, "1.1.0")); // updated
        Assert.Null(VersionMarker.RecordAndGetPrevious(marker, "1.1.0"));
        Assert.Equal("1.1.0", File.ReadAllText(marker));
    }
}
