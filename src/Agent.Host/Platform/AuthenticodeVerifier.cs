using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using PaperlessAgent.Core.Updates;

namespace PaperlessAgent.Host.Platform;

/// <summary>
/// Accepts an update package only if it carries a valid Authenticode signature (chain and
/// revocation checked by <c>WinVerifyTrust</c>) from the same publisher that signed the running
/// agent. An unsigned installation (development build) cannot verify and therefore never installs
/// updates by itself.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class AuthenticodeVerifier : IPackageVerifier
{
    private const int TrustSuccess = 0;
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private readonly string? _publisher;

    public AuthenticodeVerifier(string? expectedPublisher, string? cannotVerifyReason = null)
    {
        _publisher = expectedPublisher;
        CannotVerifyReason = expectedPublisher is null ? cannotVerifyReason ?? "no expected publisher" : null;
    }

    /// <summary>Trusts the publisher that signed <paramref name="executablePath"/> (normally the running agent).</summary>
    public static AuthenticodeVerifier ForExecutable(string executablePath)
    {
        var status = CheckSignature(executablePath);
        if (status != TrustSuccess)
        {
            return new AuthenticodeVerifier(null, $"this installation is not signed (0x{status:X8}); updates are only announced");
        }

        return new AuthenticodeVerifier(SignerSubject(executablePath), "the signer of this installation cannot be read");
    }

    public bool CanVerify => _publisher is not null;

    public string? CannotVerifyReason { get; }

    public PackageVerification Verify(string packagePath)
    {
        if (_publisher is null)
        {
            return PackageVerification.Refused(CannotVerifyReason!);
        }

        var status = CheckSignature(packagePath);
        if (status != TrustSuccess)
        {
            return PackageVerification.Refused($"no valid signature (0x{status:X8})");
        }

        var subject = SignerSubject(packagePath);
        return string.Equals(subject, _publisher, StringComparison.Ordinal)
            ? PackageVerification.Ok
            : PackageVerification.Refused($"signed by '{subject}', expected '{_publisher}'");
    }

    /// <summary>Subject of the certificate that signed the file, or null.</summary>
    public static string? SignerSubject(string path)
    {
        try
        {
#pragma warning disable SYSLIB0057 // Authenticode signer extraction has no X509CertificateLoader equivalent.
            using var certificate = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            return certificate.Subject;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    /// <summary>WinVerifyTrust result: 0 = valid and trusted, otherwise an HRESULT such as TRUST_E_NOSIGNATURE.</summary>
    public static unsafe int CheckSignature(string path)
    {
        fixed (char* file = path)
        {
            var fileInfo = new WintrustFileInfo { Size = (uint)sizeof(WintrustFileInfo), FilePath = file };
            var data = new WintrustData
            {
                Size = (uint)sizeof(WintrustData),
                UiChoice = 2, // WTD_UI_NONE
                RevocationChecks = 1, // WTD_REVOKE_WHOLECHAIN
                UnionChoice = 1, // WTD_CHOICE_FILE
                File = &fileInfo,
                StateAction = 1, // WTD_STATEACTION_VERIFY
                ProviderFlags = 0x80, // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
            };
            var action = GenericVerifyV2;
            var result = WinVerifyTrust(-1, &action, &data);
            data.StateAction = 2; // WTD_STATEACTION_CLOSE
            _ = WinVerifyTrust(-1, &action, &data);
            return result;
        }
    }

    [LibraryImport("wintrust.dll")]
    private static unsafe partial int WinVerifyTrust(nint window, Guid* action, WintrustData* data);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WintrustFileInfo
    {
        public uint Size;
        public char* FilePath;
        public nint File;
        public nint KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WintrustData
    {
        public uint Size;
        public nint PolicyCallbackData;
        public nint SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public WintrustFileInfo* File;
        public uint StateAction;
        public nint StateData;
        public char* UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public nint SignatureSettings;
    }
}
