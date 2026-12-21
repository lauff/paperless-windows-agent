using PaperlessAgent.Core.Pairing;

namespace PaperlessAgent.Tests.Protocol;

public sealed class PairingResponseTests
{
    [Theory]
    [InlineData("wss://paperless.example.com/ws/sources/agent/", true)]
    [InlineData("wss://paperless.example.com:8443/sub/ws/sources/agent/", true)]
    [InlineData("ws://127.0.0.1:8000/ws/sources/agent/", true)]
    [InlineData("ws://localhost:8000/ws/sources/agent/", true)]
    [InlineData("ws://paperless.example.com/ws/sources/agent/", false)]
    [InlineData("https://paperless.example.com/ws/sources/agent/", false)]
    [InlineData("ftp://paperless.example.com/", false)]
    [InlineData("/ws/sources/agent/", false)]
    [InlineData("not a url", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlySecureOrLoopbackWebSocketUrlsAreAccepted(string? announced, bool accepted)
    {
        var result = PairingClient.AcceptWebSocketUrl(announced);

        if (accepted)
        {
            Assert.Equal(new Uri(announced!), result);
        }
        else
        {
            Assert.Null(result);
        }
    }
}
