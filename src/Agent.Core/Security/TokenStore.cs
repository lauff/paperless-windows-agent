using System.Security.Cryptography;
using System.Text;
using PaperlessAgent.Core.Configuration;

namespace PaperlessAgent.Core.Security;

/// <summary>
/// Stores the device token encrypted in <c>token.bin</c>, separate from the settings file.
/// The token is never logged and never written in plain text.
/// </summary>
public sealed class TokenStore
{
    private static readonly byte[] Magic = "PAT1"u8.ToArray();
    private readonly AgentPaths _paths;
    private readonly ITokenProtector _protector;
    private readonly Lock _gate = new();

    public TokenStore(AgentPaths paths, ITokenProtector protector)
    {
        _paths = paths;
        _protector = protector;
    }

    /// <summary>True if a token file exists (it may still fail to decrypt).</summary>
    public bool HasToken => File.Exists(_paths.TokenFile);

    /// <summary>Returns the token, or null if none is stored or it cannot be decrypted.</summary>
    public string? Read()
    {
        lock (_gate)
        {
            if (!File.Exists(_paths.TokenFile))
            {
                return null;
            }

            try
            {
                var blob = File.ReadAllBytes(_paths.TokenFile);
                if (blob.Length <= Magic.Length || !blob.AsSpan(0, Magic.Length).SequenceEqual(Magic))
                {
                    return null;
                }

                var plain = _protector.Unprotect(blob[Magic.Length..]);
                try
                {
                    return Encoding.UTF8.GetString(plain);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plain);
                }
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    public void Write(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        lock (_gate)
        {
            _paths.EnsureCreated();
            var plain = Encoding.UTF8.GetBytes(token);
            byte[] protectedBytes;
            try
            {
                protectedBytes = _protector.Protect(plain);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }

            var temp = _paths.TokenFile + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(Magic);
                stream.Write(protectedBytes);
            }

            File.Move(temp, _paths.TokenFile, overwrite: true);
        }
    }

    /// <summary>Deletes the stored token (unpair, revoked).</summary>
    public void Delete()
    {
        lock (_gate)
        {
            if (File.Exists(_paths.TokenFile))
            {
                File.Delete(_paths.TokenFile);
            }
        }
    }
}
