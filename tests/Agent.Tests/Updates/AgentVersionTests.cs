using PaperlessAgent.Core.Updates;

namespace PaperlessAgent.Tests.Updates;

public sealed class AgentVersionTests
{
    [Theory]
    [InlineData("1.2.3", 1, 2, 3, null)]
    [InlineData("v1.2.3", 1, 2, 3, null)]
    [InlineData("1.2.3-rc.1", 1, 2, 3, "rc.1")]
    [InlineData("1.2.3+abc", 1, 2, 3, null)]
    [InlineData("0.1.0-preview+sha", 0, 1, 0, "preview")]
    public void Parses(string text, int major, int minor, int patch, string? pre)
    {
        Assert.True(AgentVersion.TryParse(text, out var v));
        Assert.Equal(new AgentVersion(major, minor, patch, pre), v);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("1.x.3")]
    [InlineData("1.2.3-")]
    [InlineData("-1.2.3")]
    [InlineData(null)]
    public void RejectsInvalid(string? text) => Assert.False(AgentVersion.TryParse(text, out _));

    [Theory]
    [InlineData("1.0.1", "1.0.0")]
    [InlineData("1.1.0", "1.0.9")]
    [InlineData("2.0.0", "1.99.99")]
    [InlineData("1.0.0", "1.0.0-rc.1")]
    [InlineData("1.0.0-rc.2", "1.0.0-rc.1")]
    [InlineData("1.0.10", "1.0.9")]
    public void Orders(string newer, string older)
    {
        Assert.True(AgentVersion.Parse(newer) > AgentVersion.Parse(older));
        Assert.True(AgentVersion.Parse(older) < AgentVersion.Parse(newer));
    }

    [Fact]
    public void EqualVersionsAreNotNewer()
    {
        Assert.False(AgentVersion.Parse("1.0.0") > AgentVersion.Parse("v1.0.0+build"));
        Assert.True(AgentVersion.Parse("1.0.0") >= AgentVersion.Parse("1.0.0"));
        Assert.Equal("1.2.3-rc.1", AgentVersion.Parse("1.2.3-rc.1").ToString());
        Assert.Equal("1.2.3", AgentVersion.Parse("1.2.3-rc.1").Core);
    }
}
