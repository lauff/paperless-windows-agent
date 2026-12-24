using System.Runtime.InteropServices;

namespace PaperlessAgent.Core.Platform;

/// <summary>
/// Linux: <c>renameat2(RENAME_NOREPLACE)</c>; there is no recycle bin. Only used for development
/// and tests; the product runs on Windows.
/// </summary>
public sealed partial class LinuxFileOperations : IFileOperations
{
    private const int AtFdCwd = -100;
    private const uint RenameNoReplace = 1;

    private readonly IFileIdentityProvider _identity = FileIdentityProviders.ForCurrentOs();

    public void Move(string source, string target, ExpectedFile expected)
    {
        Verify(source, expected);
        if (source == target)
        {
            return;
        }

        if (RenameAt2(AtFdCwd, source, AtFdCwd, target, RenameNoReplace) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            var error = errno switch
            {
                2 => FileOperationError.NotFound,
                17 => FileOperationError.NameTaken,
                18 => FileOperationError.OtherVolume,
                1 or 13 => FileOperationError.AccessDenied,
                16 => FileOperationError.Locked,
                22 or 36 => FileOperationError.Refused,
                _ => FileOperationError.Temporary,
            };
            throw new FileOperationException(error, Marshal.GetPInvokeErrorMessage(errno));
        }
    }

    public bool HasRecycleBin(string path) => false;

    public bool TryRecycle(string path, ExpectedFile expected) => false;

    public RecycledFile? FindRecycled(string folder, ExpectedFile expected) => null;

    public void Restore(RecycledFile recycled, string target, ExpectedFile expected) => throw new NotSupportedException();

    public void Delete(string path, ExpectedFile expected)
    {
        Verify(path, expected);
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new FileOperationException(FileOperationError.AccessDenied, ex.Message);
        }
    }

    private void Verify(string path, ExpectedFile expected)
    {
        var info = new FileInfo(path);
        if (!info.Exists || (expected.FileId is not null && _identity.GetFileId(path) != expected.FileId))
        {
            throw new FileOperationException(FileOperationError.NotFound, "The file is not there any more.");
        }

        if (!expected.HasSameContent(info.Length, info.LastWriteTimeUtc))
        {
            throw new FileOperationException(FileOperationError.Changed, "The file was changed.");
        }
    }

    [LibraryImport("libc", EntryPoint = "renameat2", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int RenameAt2(int oldDirectory, string oldPath, int newDirectory, string newPath, uint flags);
}
