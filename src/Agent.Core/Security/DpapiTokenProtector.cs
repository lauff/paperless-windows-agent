using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace PaperlessAgent.Core.Security;

/// <summary>
/// DPAPI with <see cref="DataProtectionScope.CurrentUser"/>: only the same Windows user on the
/// same machine can decrypt. The optional entropy binds the blob to this application.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiTokenProtector : ITokenProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("paperless-windows-agent/device-token/v1");

    public byte[] Protect(byte[] plaintext) =>
        ProtectedData.Protect(plaintext, Entropy, DataProtectionScope.CurrentUser);

    public byte[] Unprotect(byte[] protectedData) =>
        ProtectedData.Unprotect(protectedData, Entropy, DataProtectionScope.CurrentUser);
}
