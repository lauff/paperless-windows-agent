using System.Security.Cryptography;
using PaperlessAgent.Core.Indexing;
using PaperlessAgent.Core.Platform;

namespace PaperlessAgent.Core.Handlers;

/// <summary>
/// Moves a file to another volume, between a shared folder and the trash folder: copy it under a
/// temporary name, read the copy back and compare, rename it without replacing anything, and only
/// then delete the old file. At every point at least one complete file exists.
/// </summary>
internal sealed class VerifiedCopy(IFileOperations files, IFileIdentityProvider identity)
{
    private const int BufferSize = 1024 * 1024;

    public void Move(string source, string target, ExpectedFile expected)
    {
        Verify(source, expected);
        var temp = Path.Combine(Path.GetDirectoryName(target)!, $"{FileFilter.UploadTempPrefix}{Guid.NewGuid():N}.tmp");
        ExpectedFile? moved = null;
        try
        {
            var written = Copy(source, temp);
            if (!CryptographicOperations.FixedTimeEquals(written, Hash(temp)))
            {
                throw new FileOperationException(FileOperationError.Temporary, "The copy differs from the file.");
            }

            var times = new FileInfo(source);
            File.SetCreationTimeUtc(temp, times.CreationTimeUtc);
            File.SetLastWriteTimeUtc(temp, expected.Modified.UtcDateTime);
            if (OperatingSystem.IsWindows())
            {
                File.SetAttributes(temp, FileAttributes.Normal);
            }

            var copy = Describe(temp);
            files.Move(temp, target, copy);
            moved = copy;
            // Refuses if the file was changed or replaced while it was copied.
            files.Delete(source, expected);
        }
        catch
        {
            Undo(temp, source, target, moved);
            throw;
        }
    }

    public ExpectedFile Describe(string path)
    {
        var info = new FileInfo(path);
        return new ExpectedFile(identity.GetFileId(path), info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
    }

    private void Verify(string path, ExpectedFile expected)
    {
        if (!File.Exists(path) || (expected.FileId is not null && identity.GetFileId(path) is { } id && id != expected.FileId))
        {
            throw new FileOperationException(FileOperationError.NotFound, "The file is not there any more.");
        }

        var info = new FileInfo(path);
        if (!expected.HasSameContent(info.Length, info.LastWriteTimeUtc))
        {
            throw new FileOperationException(FileOperationError.Changed, "The file was changed.");
        }
    }

    private static byte[] Copy(string source, string target)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var input = Open(source);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(target, FileAttributes.Hidden | FileAttributes.NotContentIndexed);
        }

        var buffer = new byte[BufferSize];
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            output.Write(buffer, 0, read);
        }

        output.Flush(flushToDisk: true);
        return hash.GetHashAndReset();
    }

    private static byte[] Hash(string path)
    {
        using var stream = Open(path);
        return SHA256.HashData(stream);
    }

    private static FileStream Open(string path) => new(path, new FileStreamOptions
    {
        Mode = FileMode.Open,
        Access = FileAccess.Read,
        Share = FileShare.ReadWrite | FileShare.Delete,
        Options = FileOptions.SequentialScan,
    });

    private void Undo(string temp, string source, string target, ExpectedFile? moved)
    {
        try
        {
            if (moved is null)
            {
                File.Delete(temp);
            }
            else if (File.Exists(source))
            {
                files.Delete(target, moved);
            }

            // Otherwise the old file is gone or out of reach, and the copy may be the only one.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileOperationException)
        {
            // The old file is still there; an extra copy does no harm.
        }
    }
}
