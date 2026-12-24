using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;

namespace PaperlessAgent.Core.Platform;

/// <summary>
/// Puts a file into the Windows Recycle Bin with <c>IFileOperation</c>. If Windows would delete it for
/// good instead (no recycle bin on the drive, file too large), the shell says so before it starts,
/// and the operation is stopped.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class RecycleBin
{
    private const uint Silent = 0x4;
    private const uint NoConfirmation = 0x10;
    private const uint AllowUndo = 0x40;
    private const uint NoErrorUi = 0x400;
    private const uint NoConnectedElements = 0x2000; // "page.html" must not take "page_files" with it
    private const uint RecycleOnDelete = 0x0008_0000;
    private const uint EarlyFailure = 0x0010_0000;
    private const uint ClsctxAll = 0x17;

    private static readonly Guid FileOperationClass = new("3ad05575-8857-4850-9277-11b85bdb8e09");
    private static readonly Guid ShellItemId = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    /// <summary>
    /// True: the file is in the recycle bin. False: Windows would delete it for good; it is still
    /// in its place. Throws <see cref="FileOperationException"/> if it failed.
    /// </summary>
    public static bool TryRecycle(string path)
    {
        // The shell needs a single-threaded apartment.
        var result = false;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = Recycle(path);
            }
#pragma warning disable CA1031 // Rethrown on the calling thread.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                error = ex;
            }
        })
        {
            IsBackground = true,
            Name = "Recycle Bin",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return error switch
        {
            null => result,
            FileOperationException => throw error,
            _ => throw new FileOperationException(FileOperationError.Temporary, $"The Recycle Bin is not available: {error.Message}"),
        };
    }

    /// <summary>
    /// Looks for a file in the current user's recycle bin of the drive: <c>$R…</c> is the file with its
    /// old id, <c>$I…</c> the note where it was.
    /// </summary>
    public static RecycledFile? Find(string folder, ExpectedFile expected)
    {
        using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
        var root = Path.GetPathRoot(Path.GetFullPath(folder));
        if (root is null || user.User is not { } sid)
        {
            return null;
        }

        var bin = Path.Combine(root, "$Recycle.Bin", sid.Value);
        var identity = new WindowsFileIdentityProvider();
        try
        {
            foreach (var record in Directory.EnumerateFiles(bin, "$I*"))
            {
                var file = Path.Combine(bin, "$R" + Path.GetFileName(record)[2..]);
                if (ReadRecord(record) is { } note && note.Size == expected.Size && identity.GetFileId(file) == expected.FileId)
                {
                    return new RecycledFile(file, note.OriginalPath, record);
                }
            }
        }
        catch (DirectoryNotFoundException)
        {
            // Nothing was deleted on this drive yet.
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new FileOperationException(FileOperationError.AccessDenied, ex.Message);
        }

        return null;
    }

    /// <summary>Removes the note about a file that was taken out. Explorer ignores one that stays.</summary>
    public static void Forget(RecycledFile recycled)
    {
        try
        {
            File.Delete(recycled.Record);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static RecycleRecord? ReadRecord(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return stream.Length <= RecycleRecord.MaxLength ? RecycleRecord.Parse(ReadAll(stream)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static byte[] ReadAll(FileStream stream)
    {
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }

    private static bool Recycle(string path)
    {
        Marshal.ThrowExceptionForHR(CoCreateInstance(FileOperationClass, IntPtr.Zero, ClsctxAll, typeof(IFileOperation).GUID, out var operation));
        if (SHCreateItemFromParsingName(path, IntPtr.Zero, ShellItemId, out var item) < 0)
        {
            return false; // the shell cannot handle this path, e.g. because it is too long
        }

        try
        {
            var sink = new DeleteSink();
            operation.SetOperationFlags(Silent | NoConfirmation | AllowUndo | NoErrorUi | NoConnectedElements | RecycleOnDelete | EarlyFailure);
            operation.DeleteItem(item, sink);
            var result = operation.PerformOperations();
            if (sink.WouldDeleteForGood)
            {
                return false;
            }

            if (sink.Result is null or < 0 || result < 0)
            {
                var code = sink.Result is < 0 ? sink.Result.Value : result;
                throw new FileOperationException(FileOperationError.Locked, $"Windows could not move the file to the Recycle Bin (0x{code:X8}).");
            }

            return true;
        }
        finally
        {
            Marshal.Release(item);
        }
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid classId, IntPtr outer, uint context, in Guid interfaceId, out IFileOperation instance);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHCreateItemFromParsingName(string path, IntPtr bindContext, in Guid interfaceId, out IntPtr item);

    /// <summary>Stops a deletion that would not go to the recycle bin.</summary>
    [GeneratedComClass]
    internal sealed partial class DeleteSink : IFileOperationProgressSink
    {
        private const uint DeleteRecycleIfPossible = 0x80;
        private const int Abort = unchecked((int)0x80004004);

        public bool WouldDeleteForGood { get; private set; }

        /// <summary>HRESULT of the deletion; null if it was not reached.</summary>
        public int? Result { get; private set; }

        public int StartOperations() => 0;

        public int FinishOperations(int result) => 0;

        public int PreRenameItem(uint flags, IntPtr item, IntPtr newName) => 0;

        public int PostRenameItem(uint flags, IntPtr item, IntPtr newName, int result, IntPtr created) => 0;

        public int PreMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr newName) => 0;

        public int PostMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr newName, int result, IntPtr created) => 0;

        public int PreCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr newName) => 0;

        public int PostCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr newName, int result, IntPtr created) => 0;

        public int PreDeleteItem(uint flags, IntPtr item)
        {
            if ((flags & DeleteRecycleIfPossible) != 0)
            {
                return 0;
            }

            WouldDeleteForGood = true;
            return Abort;
        }

        public int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr created)
        {
            Result = result;
            return 0;
        }

        public int PreNewItem(uint flags, IntPtr folder, IntPtr newName) => 0;

        public int PostNewItem(uint flags, IntPtr folder, IntPtr newName, IntPtr template, uint attributes, int result, IntPtr created) => 0;

        public int UpdateProgress(uint total, uint soFar) => 0;

        public int ResetTimer() => 0;

        public int PauseTimer() => 0;

        public int ResumeTimer() => 0;
    }
}

/// <summary>Shell file operations; all methods up to the last one used, in vtable order.</summary>
[GeneratedComInterface]
[Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
internal partial interface IFileOperation
{
    void Advise(IntPtr sink, out uint cookie);

    void Unadvise(uint cookie);

    void SetOperationFlags(uint flags);

    void SetProgressMessage(IntPtr message);

    void SetProgressDialog(IntPtr dialog);

    void SetProperties(IntPtr properties);

    void SetOwnerWindow(IntPtr window);

    void ApplyPropertiesToItem(IntPtr item);

    void ApplyPropertiesToItems(IntPtr items);

    void RenameItem(IntPtr item, IntPtr newName, IntPtr sink);

    void RenameItems(IntPtr items, IntPtr newName);

    void MoveItem(IntPtr item, IntPtr folder, IntPtr newName, IntPtr sink);

    void MoveItems(IntPtr items, IntPtr folder);

    void CopyItem(IntPtr item, IntPtr folder, IntPtr copyName, IntPtr sink);

    void CopyItems(IntPtr items, IntPtr folder);

    void DeleteItem(IntPtr item, IFileOperationProgressSink sink);

    void DeleteItems(IntPtr items);

    void NewItem(IntPtr folder, uint attributes, IntPtr name, IntPtr template, IntPtr sink);

    [PreserveSig]
    int PerformOperations();
}

[GeneratedComInterface]
[Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2")]
internal partial interface IFileOperationProgressSink
{
    [PreserveSig]
    int StartOperations();

    [PreserveSig]
    int FinishOperations(int result);

    [PreserveSig]
    int PreRenameItem(uint flags, IntPtr item, IntPtr newName);

    [PreserveSig]
    int PostRenameItem(uint flags, IntPtr item, IntPtr newName, int result, IntPtr created);

    [PreserveSig]
    int PreMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr newName);

    [PreserveSig]
    int PostMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr newName, int result, IntPtr created);

    [PreserveSig]
    int PreCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr newName);

    [PreserveSig]
    int PostCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr newName, int result, IntPtr created);

    [PreserveSig]
    int PreDeleteItem(uint flags, IntPtr item);

    [PreserveSig]
    int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr created);

    [PreserveSig]
    int PreNewItem(uint flags, IntPtr folder, IntPtr newName);

    [PreserveSig]
    int PostNewItem(uint flags, IntPtr folder, IntPtr newName, IntPtr template, uint attributes, int result, IntPtr created);

    [PreserveSig]
    int UpdateProgress(uint total, uint soFar);

    [PreserveSig]
    int ResetTimer();

    [PreserveSig]
    int PauseTimer();

    [PreserveSig]
    int ResumeTimer();
}
