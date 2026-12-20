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
    private static readonly byte[] MagicWithExpiry = "PAP1"u8.ToArray();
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
            return ReadFile(_paths.TokenFile);
        }
    }

    /// <summary>
    /// Stores a rotated token. The current token is kept as the previous one until
    /// <paramref name="oldValidUntil"/>, so the agent can fall back to it if the server does not
    /// accept the new one (<see cref="TryRestorePrevious"/>). Both files are written atomically
    /// and flushed, so a crash at any point leaves either the old or the new token readable.
    /// </summary>
    public void Rotate(string newToken, DateTimeOffset? oldValidUntil)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newToken);
        lock (_gate)
        {
            var current = ReadFile(_paths.TokenFile);
            if (current is not null && current != newToken && oldValidUntil is { } until)
            {
                WriteFile(_paths.PreviousTokenFile, current, until);
            }
            else
            {
                DeleteFile(_paths.PreviousTokenFile);
            }

            WriteFile(_paths.TokenFile, newToken, null);
        }
    }

    /// <summary>
    /// After the server rejected the current token: makes the previous token current again if
    /// its grace period has not ended. Returns false (and forgets an expired previous token)
    /// otherwise. Works at most once per rotation.
    /// </summary>
    public bool TryRestorePrevious(DateTimeOffset now)
    {
        lock (_gate)
        {
            var previous = ReadFile(_paths.PreviousTokenFile, out var validUntil);
            DeleteFile(_paths.PreviousTokenFile);
            if (previous is null || validUntil is null || validUntil <= now)
            {
                return false;
            }

            WriteFile(_paths.TokenFile, previous, null);
            return true;
        }
    }

    private string? ReadFile(string path) => ReadFile(path, out _);

    private string? ReadFile(string path, out DateTimeOffset? validUntil)
    {
        validUntil = null;
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var blob = File.ReadAllBytes(path);
            if (blob.Length > Magic.Length + 8 && blob.AsSpan(0, Magic.Length).SequenceEqual(MagicWithExpiry))
            {
                validUntil = new DateTimeOffset(System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(blob.AsSpan(Magic.Length, 8)), TimeSpan.Zero);
                blob = [.. Magic, .. blob.AsSpan(Magic.Length + 8)];
            }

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

    public void Write(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        lock (_gate)
        {
            DeleteFile(_paths.PreviousTokenFile);
            WriteFile(_paths.TokenFile, token, null);
        }
    }

    private void WriteFile(string path, string token, DateTimeOffset? validUntil)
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

        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            if (validUntil is { } until)
            {
                stream.Write(MagicWithExpiry);
                Span<byte> ticks = stackalloc byte[8];
                System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(ticks, until.UtcTicks);
                stream.Write(ticks);
            }
            else
            {
                stream.Write(Magic);
            }

            stream.Write(protectedBytes);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temp, path, overwrite: true);
    }

    private static void DeleteFile(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <summary>Deletes the stored token (unpair, revoked).</summary>
    public void Delete()
    {
        lock (_gate)
        {
            DeleteFile(_paths.TokenFile);
            DeleteFile(_paths.PreviousTokenFile);
        }
    }
}
