using System.Buffers;
using System.Security.Cryptography;

namespace PaperlessAgent.Core.Hashing;

/// <summary>SHA-256 (hex) and QuickXorHash (Base64) of one content, computed in a single pass.</summary>
public sealed record ContentHashes(string Sha256, string QuickXorHash, long Size);

public static class ContentHasher
{
    private const int BufferSize = 1024 * 1024;

    /// <summary>
    /// Opens a file for hashing: read-only and sharing read, write and delete, so the user's
    /// programs are never blocked (they may even delete or replace the file meanwhile).
    /// </summary>
    public static FileStream OpenShared(string path) => new(
        path,
        new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            Options = FileOptions.SequentialScan | FileOptions.Asynchronous,
            BufferSize = 0,
        });

    public static async Task<ContentHashes> HashStreamAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var qxh = new QuickXorHash();
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken).ConfigureAwait(false)) > 0)
            {
                sha.AppendData(buffer, 0, read);
                qxh.Append(buffer.AsSpan(0, read));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return new ContentHashes(Convert.ToHexStringLower(sha.GetHashAndReset()), qxh.GetHashBase64(), qxh.Length);
    }

    public static async Task<ContentHashes> HashFileAsync(string path, CancellationToken cancellationToken = default)
    {
        var stream = OpenShared(path);
        await using (stream.ConfigureAwait(false))
        {
            return await HashStreamAsync(stream, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Synchronous variant for the background hashing thread.</summary>
    public static ContentHashes HashFile(string path, CancellationToken cancellationToken = default)
    {
        using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            Options = FileOptions.SequentialScan,
            BufferSize = 0,
        });
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var qxh = new QuickXorHash();
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            int read;
            while ((read = stream.Read(buffer, 0, BufferSize)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sha.AppendData(buffer, 0, read);
                qxh.Append(buffer.AsSpan(0, read));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return new ContentHashes(Convert.ToHexStringLower(sha.GetHashAndReset()), qxh.GetHashBase64(), qxh.Length);
    }

    public static ContentHashes HashBytes(ReadOnlySpan<byte> data)
    {
        var qxh = new QuickXorHash();
        qxh.Append(data);
        return new ContentHashes(Convert.ToHexStringLower(SHA256.HashData(data)), qxh.GetHashBase64(), data.Length);
    }
}
