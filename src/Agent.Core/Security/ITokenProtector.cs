namespace PaperlessAgent.Core.Security;

/// <summary>Encrypts secrets at rest. Production: DPAPI, current user scope.</summary>
public interface ITokenProtector
{
    byte[] Protect(byte[] plaintext);

    /// <summary>Decrypts data; throws <see cref="System.Security.Cryptography.CryptographicException"/> if it cannot.</summary>
    byte[] Unprotect(byte[] protectedData);
}
