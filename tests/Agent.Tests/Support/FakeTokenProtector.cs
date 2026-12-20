using System.Security.Cryptography;
using PaperlessAgent.Core.Security;

namespace PaperlessAgent.Tests.Support;

/// <summary>Test protector: AES-GCM with a fixed key, so tampering is detected like with DPAPI.</summary>
public sealed class FakeTokenProtector : ITokenProtector
{
    private readonly byte[] _key;

    public FakeTokenProtector(byte keySeed = 1)
    {
        _key = Enumerable.Repeat(keySeed, 32).ToArray();
    }

    public byte[] Protect(byte[] plaintext)
    {
        using var aes = new AesGcm(_key, 16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plaintext.Length];
        var tag = new byte[16];
        aes.Encrypt(nonce, plaintext, cipher, tag);
        return [.. nonce, .. tag, .. cipher];
    }

    public byte[] Unprotect(byte[] protectedData)
    {
        using var aes = new AesGcm(_key, 16);
        var nonce = protectedData[..12];
        var tag = protectedData[12..28];
        var cipher = protectedData[28..];
        var plain = new byte[cipher.Length];
        aes.Decrypt(nonce, cipher, tag, plain);
        return plain;
    }
}
