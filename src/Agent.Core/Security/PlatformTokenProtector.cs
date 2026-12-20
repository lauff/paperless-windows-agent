namespace PaperlessAgent.Core.Security;

/// <summary>The token protector for the current OS: DPAPI on Windows; elsewhere none is available.</summary>
public static class PlatformTokenProtector
{
    public static ITokenProtector Create() =>
        OperatingSystem.IsWindows() ? new DpapiTokenProtector() : new UnavailableTokenProtector();

    /// <summary>Refuses to store secrets on platforms without DPAPI (the product runs on Windows only).</summary>
    private sealed class UnavailableTokenProtector : ITokenProtector
    {
        public byte[] Protect(byte[] plaintext) =>
            throw new PlatformNotSupportedException("Secure token storage requires Windows (DPAPI).");

        public byte[] Unprotect(byte[] protectedData) =>
            throw new System.Security.Cryptography.CryptographicException("Secure token storage requires Windows (DPAPI).");
    }
}
