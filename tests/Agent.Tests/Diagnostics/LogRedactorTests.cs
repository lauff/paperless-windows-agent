using PaperlessAgent.Core.Diagnostics;

namespace PaperlessAgent.Tests.Diagnostics;

public sealed class LogRedactorTests
{
    private const string Secret = "dGhpcy1pcy1hLXNlY3JldA";

    [Theory]
    [InlineData("Authorization: Bearer " + Secret)]
    [InlineData("bearer " + Secret + " sent")]
    [InlineData("{\"token\":\"" + Secret + "\",\"old_valid_until\":\"x\"}")]
    [InlineData("{\"device_token\": \"" + Secret + "\"}")]
    [InlineData("token=" + Secret + "&x=1")]
    [InlineData("Token: " + Secret)]
    [InlineData("https://paperless.example/sources#pair=" + Secret)]
    [InlineData("https://paperless.example/?pair=" + Secret + "&a=b")]
    [InlineData("{\"pairing_code\":\"" + Secret + "\"}")]
    public void SecretsAreMasked(string text)
    {
        var redacted = LogRedactor.Redact(text);

        Assert.DoesNotContain(Secret, redacted, StringComparison.Ordinal);
        Assert.Contains(LogRedactor.Mask, redacted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Connection to wss://p.example/ws/sources/agent/ ended (close 4401 unauthorized): x; retry in 00:00:05")]
    [InlineData("Scan of share s-docs: 3 created, 0 modified")]
    [InlineData("Upload created /2024/Scan (1).pdf (52311 bytes)")]
    [InlineData("close code 4409")]
    public void OrdinaryMessagesAreUnchanged(string text) =>
        Assert.Equal(text, LogRedactor.Redact(text));
}
