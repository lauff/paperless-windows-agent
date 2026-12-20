using System.Runtime.Versioning;
using PaperlessAgent.Host.Platform;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Updates;

/// <summary>
/// Signature checks against real files: the .NET runtime's own assemblies are Authenticode-signed
/// by Microsoft, so they stand in for a signed package.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AuthenticodeVerifierTests
{
    private static string SignedFile => typeof(object).Assembly.Location;

    [WindowsFact]
    public void SignedFileIsTrustedAndHasAPublisher()
    {
        Assert.Equal(0, AuthenticodeVerifier.CheckSignature(SignedFile));
        Assert.Contains("Microsoft", AuthenticodeVerifier.SignerSubject(SignedFile), StringComparison.Ordinal);
    }

    [WindowsFact]
    public void PackageFromTheSamePublisherIsAccepted()
    {
        var verifier = AuthenticodeVerifier.ForExecutable(SignedFile);
        Assert.True(verifier.CanVerify);
        Assert.True(verifier.Verify(SignedFile).Trusted);
    }

    [WindowsFact]
    public void PackageFromAnotherPublisherIsRefused()
    {
        var verifier = new AuthenticodeVerifier("CN=Someone Else, O=Someone Else");
        var result = verifier.Verify(SignedFile);
        Assert.False(result.Trusted);
        Assert.Contains("expected 'CN=Someone Else", result.Reason, StringComparison.Ordinal);
    }

    [WindowsFact]
    public void UnsignedPackageIsRefused()
    {
        using var dir = new TempDirectory();
        var unsigned = dir.Combine("PaperlessAgent-9.9.9-x64.msi");
        File.WriteAllBytes(unsigned, new byte[4096]);
        var result = AuthenticodeVerifier.ForExecutable(SignedFile).Verify(unsigned);
        Assert.False(result.Trusted);
        Assert.Contains("no valid signature", result.Reason, StringComparison.Ordinal);
    }

    [WindowsFact]
    public void TamperedPackageIsRefused()
    {
        using var dir = new TempDirectory();
        var copy = dir.Combine("tampered.dll");
        var bytes = File.ReadAllBytes(SignedFile);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(copy, bytes);
        Assert.NotEqual(0, AuthenticodeVerifier.CheckSignature(copy));
        Assert.False(AuthenticodeVerifier.ForExecutable(SignedFile).Verify(copy).Trusted);
    }

    [WindowsFact]
    public void UnsignedInstallationCannotVerify()
    {
        using var dir = new TempDirectory();
        var exe = dir.Combine("PaperlessAgent.exe");
        File.WriteAllBytes(exe, new byte[1024]);
        var verifier = AuthenticodeVerifier.ForExecutable(exe);
        Assert.False(verifier.CanVerify);
        Assert.Contains("not signed", verifier.CannotVerifyReason, StringComparison.Ordinal);
        Assert.False(verifier.Verify(SignedFile).Trusted);
    }

    [WindowsFact]
    public void MsiexecRunsSilentlyWithALog() =>
        Assert.Equal(
            @"/i ""C:\data\updates\PaperlessAgent-9.9.9-x64.msi"" /qn /norestart /l*v ""C:\data\updates\install-9.9.9.log""",
            MsiUpdateInstaller.MsiArguments(@"C:\data\updates\PaperlessAgent-9.9.9-x64.msi", @"C:\data\updates\install-9.9.9.log"));

    [WindowsFact]
    public void HelperWaitsForTheInstallerThenRestartsTheAgent()
    {
        var script = MsiUpdateInstaller.Script(
            @"C:\Windows\System32\msiexec.exe",
            @"C:\Users\O'Brien\AppData\Local\PaperlessAgent\updates\PaperlessAgent-9.9.9-x64.msi",
            @"C:\Users\O'Brien\AppData\Local\PaperlessAgent\updates\install-9.9.9.log",
            @"C:\Users\O'Brien\AppData\Local\Programs\Paperless Agent\PaperlessAgent.exe");
        Assert.Equal(
            "Start-Process -FilePath 'C:\\Windows\\System32\\msiexec.exe' -ArgumentList '/i \"C:\\Users\\O''Brien\\AppData\\Local\\PaperlessAgent\\updates\\PaperlessAgent-9.9.9-x64.msi\" /qn /norestart /l*v \"C:\\Users\\O''Brien\\AppData\\Local\\PaperlessAgent\\updates\\install-9.9.9.log\"' -Wait -WindowStyle Hidden; "
            + "Start-Process -FilePath 'C:\\Users\\O''Brien\\AppData\\Local\\Programs\\Paperless Agent\\PaperlessAgent.exe' -ArgumentList '--background'",
            script);
    }
}
