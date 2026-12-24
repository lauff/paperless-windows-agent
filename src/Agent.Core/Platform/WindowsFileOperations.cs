using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace PaperlessAgent.Core.Platform;

/// <summary>
/// Windows: the file is opened without letting anybody write to it, compared with the expected
/// one, and moved or deleted <b>through the same handle</b>. So exactly the file that was checked is
/// changed, even if another one takes its path in the meantime. <c>File.Move</c> is not used,
/// because it silently copies across volumes.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsFileOperations : IFileOperations
{
    private const uint DeleteAccess = 0x00010000;
    private const uint GenericRead = 0x80000000;
    private const uint FileReadAttributes = 0x80;
    private const uint ShareReadAndDelete = 0x1 | 0x4;
    private const uint OpenExisting = 3;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const int FileRenameInfoClass = 3;
    private const int FileDispositionInfoClass = 4;

    public void Move(string source, string target, ExpectedFile expected)
    {
        using var file = Open(source, DeleteAccess | FileReadAttributes);
        Verify(file, expected);
        if (!string.Equals(source, target, StringComparison.Ordinal))
        {
            Rename(file, ExtendedPath(target));
        }
    }

    public bool TryRecycle(string path, ExpectedFile expected)
    {
        if (!HasRecycleBin(path))
        {
            return false;
        }

        // The shell only takes a path, so keep the checked file from being written to meanwhile.
        using var guard = Open(path, GenericRead | FileReadAttributes);
        Verify(guard, expected);
        return RecycleBin.TryRecycle(path);
    }

    public RecycledFile? FindRecycled(string folder, ExpectedFile expected) =>
        expected.FileId is not null && HasRecycleBin(folder) ? RecycleBin.Find(folder, expected) : null;

    public void Restore(RecycledFile recycled, string target, ExpectedFile expected)
    {
        ArgumentNullException.ThrowIfNull(recycled);
        Move(recycled.Path, target, expected);
        RecycleBin.Forget(recycled);
    }

    public void Delete(string path, ExpectedFile expected)
    {
        using var file = Open(path, DeleteAccess | FileReadAttributes);
        Verify(file, expected);
        byte delete = 1;
        unsafe
        {
            if (!SetFileInformationByHandle(file, FileDispositionInfoClass, &delete, 1))
            {
                throw Error(Marshal.GetLastPInvokeError());
            }
        }
    }

    /// <summary>Network and removable drives have no recycle bin; the shell decides for the others.</summary>
    public bool HasRecycleBin(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            return new DriveInfo(path).DriveType == DriveType.Fixed;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary><c>\\?\</c> form, so that paths longer than 260 characters work.</summary>
    internal static string ExtendedPath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path;
        }

        return path.StartsWith(@"\\", StringComparison.Ordinal) ? string.Concat(@"\\?\UNC\", path.AsSpan(2)) : @"\\?\" + path;
    }

    private static SafeFileHandle Open(string path, uint access)
    {
        var handle = CreateFileW(ExtendedPath(path), access, ShareReadAndDelete, IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint, IntPtr.Zero);
        if (!handle.IsInvalid)
        {
            return handle;
        }

        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw Error(error);
    }

    private static void Verify(SafeFileHandle file, ExpectedFile expected)
    {
        if (expected.FileId is not null && WindowsFileIdentityProvider.GetFileId(file) != expected.FileId)
        {
            throw new FileOperationException(FileOperationError.NotFound, "Another file is in its place.");
        }

        if (!expected.HasSameContent(RandomAccess.GetLength(file), File.GetLastWriteTimeUtc(file)))
        {
            throw new FileOperationException(FileOperationError.Changed, "The file was changed.");
        }
    }

    /// <summary><c>FILE_RENAME_INFO</c> with <c>ReplaceIfExists = FALSE</c>.</summary>
    private static unsafe void Rename(SafeFileHandle file, string target)
    {
        var nameOffset = (2 * sizeof(nint)) + sizeof(uint);
        var nameBytes = target.Length * sizeof(char);
        var buffer = new byte[nameOffset + nameBytes + (2 * sizeof(char))];
        fixed (byte* p = buffer)
        {
            *(uint*)(p + (2 * sizeof(nint))) = (uint)nameBytes;
            target.CopyTo(new Span<char>(p + nameOffset, target.Length));
            if (!SetFileInformationByHandle(file, FileRenameInfoClass, p, (uint)buffer.Length))
            {
                throw Error(Marshal.GetLastPInvokeError());
            }
        }
    }

    internal static FileOperationException Error(int code)
    {
        var error = code switch
        {
            2 or 3 => FileOperationError.NotFound,
            5 or 19 => FileOperationError.AccessDenied, // also read-only files (delete) and write-protected drives
            17 => FileOperationError.OtherVolume,
            32 or 33 or 1224 => FileOperationError.Locked,
            80 or 183 => FileOperationError.NameTaken,
            50 or 87 or 123 or 161 or 206 => FileOperationError.Refused,
            _ => FileOperationError.Temporary,
        };
        return new FileOperationException(error, Marshal.GetPInvokeErrorMessage(code));
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetFileInformationByHandle(
        SafeFileHandle file, int fileInformationClass, void* fileInformation, uint bufferSize);
}
