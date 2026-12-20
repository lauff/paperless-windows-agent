using PaperlessAgent.Core;

namespace PaperlessAgent.Tests;

public class AgentInfoTests
{
    [Fact]
    public void SubprotocolMatchesProtocolV1() => Assert.Equal("paperless-agent.v1", AgentInfo.Subprotocol);

    [Fact]
    public void SpeaksProtocolVersion1() => Assert.Contains(1, AgentInfo.ProtocolVersions);

    [Fact]
    public void VersionHasNoBuildMetadata()
    {
        Assert.False(string.IsNullOrWhiteSpace(AgentInfo.Version));
        Assert.DoesNotContain("+", AgentInfo.Version, StringComparison.Ordinal);
    }
}
