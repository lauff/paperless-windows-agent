using System.Runtime.Versioning;
using System.Text;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Security;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Security;

public sealed class TokenStoreTests : IDisposable
{
    private const string Token = "dGhpcy1pcy1hLXRlc3QtdG9rZW4tMjU2LWJpdHMtbG9uZy1lbm91Z2g";
    private readonly TempDirectory _dir = new();
    private readonly AgentPaths _paths;

    public TokenStoreTests() => _paths = new AgentPaths(_dir.Path);

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void NoTokenInitially()
    {
        var store = new TokenStore(_paths, new FakeTokenProtector());
        Assert.False(store.HasToken);
        Assert.Null(store.Read());
    }

    [Fact]
    public void WriteReadRoundTrip()
    {
        var store = new TokenStore(_paths, new FakeTokenProtector());
        store.Write(Token);

        Assert.True(store.HasToken);
        Assert.Equal(Token, new TokenStore(_paths, new FakeTokenProtector()).Read());
        Assert.False(File.Exists(_paths.TokenFile + ".tmp"));
    }

    [Fact]
    public void TokenIsNotStoredInPlainText()
    {
        new TokenStore(_paths, new FakeTokenProtector()).Write(Token);
        var raw = File.ReadAllBytes(_paths.TokenFile);
        Assert.DoesNotContain(Token, Encoding.UTF8.GetString(raw), StringComparison.Ordinal);
        Assert.DoesNotContain(Token, Encoding.Latin1.GetString(raw), StringComparison.Ordinal);
    }

    [Fact]
    public void OtherKeyCannotReadToken()
    {
        new TokenStore(_paths, new FakeTokenProtector(1)).Write(Token);
        Assert.Null(new TokenStore(_paths, new FakeTokenProtector(2)).Read());
    }

    [Fact]
    public void TamperedFileReadsAsNoToken()
    {
        new TokenStore(_paths, new FakeTokenProtector()).Write(Token);
        var raw = File.ReadAllBytes(_paths.TokenFile);
        raw[^1] ^= 0xFF;
        File.WriteAllBytes(_paths.TokenFile, raw);

        Assert.Null(new TokenStore(_paths, new FakeTokenProtector()).Read());
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 1, 2, 3 })]
    [InlineData(new byte[] { (byte)'P', (byte)'A', (byte)'T', (byte)'1' })]
    public void GarbageFileReadsAsNoToken(byte[] content)
    {
        File.WriteAllBytes(_paths.TokenFile, content);
        Assert.Null(new TokenStore(_paths, new FakeTokenProtector()).Read());
    }

    [Fact]
    public void DeleteRemovesToken()
    {
        var store = new TokenStore(_paths, new FakeTokenProtector());
        store.Write(Token);
        store.Delete();
        store.Delete();

        Assert.False(store.HasToken);
        Assert.Null(store.Read());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void RejectsEmptyToken(string token) =>
        Assert.ThrowsAny<ArgumentException>(() => new TokenStore(_paths, new FakeTokenProtector()).Write(token));

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void DpapiRoundTripAndNoPlainText()
    {
        var store = new TokenStore(_paths, new DpapiTokenProtector());
        store.Write(Token);

        Assert.Equal(Token, store.Read());
        var raw = File.ReadAllBytes(_paths.TokenFile);
        Assert.DoesNotContain(Token, Encoding.UTF8.GetString(raw), StringComparison.Ordinal);
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void DpapiBlobIsBoundToCurrentUserScopeAndEntropy()
    {
        var protector = new DpapiTokenProtector();
        var blob = protector.Protect(Encoding.UTF8.GetBytes(Token));

        // Without the application entropy the blob does not decrypt, even for the same user.
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() =>
            System.Security.Cryptography.ProtectedData.Unprotect(
                blob, null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
        Assert.Equal(Token, Encoding.UTF8.GetString(protector.Unprotect(blob)));
    }
}
