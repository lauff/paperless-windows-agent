using System.Text;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Security;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Security;

/// <summary>Token rotation in the store: durable, crash-safe, with a one-shot fallback.</summary>
public sealed class TokenRotationTests : IDisposable
{
    private const string Old = "old-token-0123456789";
    private const string New = "new-token-9876543210";
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private readonly TempDirectory _dir = new();
    private readonly AgentPaths _paths;

    public TokenRotationTests() => _paths = new AgentPaths(_dir.Path);

    public void Dispose() => _dir.Dispose();

    private TokenStore Store() => new(_paths, new FakeTokenProtector());

    [Fact]
    public void RotateStoresNewTokenAndKeepsPreviousUntilGraceEnds()
    {
        Store().Write(Old);

        Store().Rotate(New, Now.AddMinutes(10));

        Assert.Equal(New, Store().Read());
        Assert.True(File.Exists(_paths.PreviousTokenFile));
        Assert.True(File.ReadAllBytes(_paths.PreviousTokenFile).AsSpan().IndexOf(Encoding.UTF8.GetBytes(Old)) < 0, "previous token stored in plain text");
        Assert.False(File.Exists(_paths.TokenFile + ".tmp"));
        Assert.False(File.Exists(_paths.PreviousTokenFile + ".tmp"));
    }

    [Fact]
    public void PreviousTokenCanBeRestoredOnceWithinGrace()
    {
        Store().Write(Old);
        Store().Rotate(New, Now.AddMinutes(10));

        Assert.True(Store().TryRestorePrevious(Now.AddMinutes(5)));
        Assert.Equal(Old, Store().Read());
        Assert.False(File.Exists(_paths.PreviousTokenFile));
        Assert.False(Store().TryRestorePrevious(Now.AddMinutes(5)));
        Assert.Equal(Old, Store().Read());
    }

    [Fact]
    public void ExpiredPreviousTokenIsForgotten()
    {
        Store().Write(Old);
        Store().Rotate(New, Now.AddMinutes(10));

        Assert.False(Store().TryRestorePrevious(Now.AddMinutes(10)));
        Assert.Equal(New, Store().Read());
        Assert.False(File.Exists(_paths.PreviousTokenFile));
    }

    [Fact]
    public void RotateWithoutGraceKeepsNoPrevious()
    {
        Store().Write(Old);
        Store().Rotate(New, null);

        Assert.Equal(New, Store().Read());
        Assert.False(File.Exists(_paths.PreviousTokenFile));
        Assert.False(Store().TryRestorePrevious(Now));
    }

    [Fact]
    public void RepeatedRotationToTheSameTokenKeepsNoPrevious()
    {
        Store().Write(New);
        Store().Rotate(New, Now.AddMinutes(10));

        Assert.False(File.Exists(_paths.PreviousTokenFile));
    }

    [Fact]
    public void PairingAndDeleteForgetThePreviousToken()
    {
        Store().Write(Old);
        Store().Rotate(New, Now.AddMinutes(10));
        Store().Write("paired-again-token");
        Assert.False(File.Exists(_paths.PreviousTokenFile));

        Store().Rotate(New, Now.AddMinutes(10));
        Store().Delete();
        Assert.False(File.Exists(_paths.TokenFile));
        Assert.False(File.Exists(_paths.PreviousTokenFile));
        Assert.False(Store().TryRestorePrevious(Now));
    }

    [Fact]
    public void LeftoverTempFilesFromACrashAreIgnoredAndReplaced()
    {
        Store().Write(Old);
        File.WriteAllBytes(_paths.TokenFile + ".tmp", [1, 2, 3]);
        File.WriteAllBytes(_paths.PreviousTokenFile + ".tmp", [4, 5]);

        Assert.Equal(Old, Store().Read());
        Store().Rotate(New, Now.AddMinutes(10));

        Assert.Equal(New, Store().Read());
        Assert.True(Store().TryRestorePrevious(Now));
        Assert.Equal(Old, Store().Read());
    }

    [Theory]
    [InlineData(new byte[] { (byte)'P', (byte)'A', (byte)'P', (byte)'1' })]
    [InlineData(new byte[] { (byte)'P', (byte)'A', (byte)'P', (byte)'1', 0, 0, 0, 0, 0, 0, 0, 1 })]
    [InlineData(new byte[] { 9, 9, 9 })]
    public void DamagedPreviousTokenIsNotRestored(byte[] content)
    {
        Store().Write(New);
        File.WriteAllBytes(_paths.PreviousTokenFile, content);

        Assert.False(Store().TryRestorePrevious(Now));
        Assert.Equal(New, Store().Read());
        Assert.False(File.Exists(_paths.PreviousTokenFile));
    }
}
