namespace PaperlessAgent.Core.Platform;

/// <summary>The file as the server knows it. Only a file that still matches may be changed.</summary>
/// <param name="FileId">Stable id, or null if the server has none (file systems without stable ids).</param>
/// <param name="Size">Size in bytes.</param>
/// <param name="Modified">Last write time; compared in microseconds, the precision of the server.</param>
public sealed record ExpectedFile(string? FileId, long Size, DateTimeOffset Modified)
{
    public bool HasSameContent(long size, DateTime modifiedUtc) =>
        size == Size && modifiedUtc.Ticks / TimeSpan.TicksPerMicrosecond == Modified.UtcTicks / TimeSpan.TicksPerMicrosecond;
}

/// <summary>Why a file operation was not carried out. Nothing was changed.</summary>
public enum FileOperationError
{
    NotFound,

    /// <summary>The file is not the expected one any more.</summary>
    Changed,

    /// <summary>The target exists.</summary>
    NameTaken,

    /// <summary>Another program has the file open.</summary>
    Locked,

    /// <summary>The target is on another volume.</summary>
    OtherVolume,

    AccessDenied,

    /// <summary>Invalid or too long name, or not supported there. Trying again is pointless.</summary>
    Refused,

    /// <summary>Anything else, e.g. a network drive that is gone. Worth another try later.</summary>
    Temporary,
}

public sealed class FileOperationException(FileOperationError error, string message) : Exception(message)
{
    public FileOperationError Error { get; } = error;
}

/// <summary>A file in the recycle bin.</summary>
/// <param name="Path">Where it is now.</param>
/// <param name="OriginalPath">Where it was deleted.</param>
/// <param name="Record">The recycle bin's note about it.</param>
public sealed record RecycledFile(string Path, string OriginalPath, string Record);

/// <summary>
/// The only operations that change an existing file. They compare the file with the expected one
/// and throw <see cref="FileOperationException"/> without having changed anything.
/// </summary>
public interface IFileOperations
{
    /// <summary>
    /// Moves or renames a file in one step. Never replaces a file and never copies: a target on
    /// another volume is <see cref="FileOperationError.OtherVolume"/>.
    /// </summary>
    void Move(string source, string target, ExpectedFile expected);

    /// <summary>Whether files deleted at this path normally go to the recycle bin.</summary>
    bool HasRecycleBin(string path);

    /// <summary>
    /// Puts a file into the recycle bin. False if there is none or it would not keep the file; the
    /// file is still in its place then.
    /// </summary>
    bool TryRecycle(string path, ExpectedFile expected);

    /// <summary>Deletes a file for good.</summary>
    void Delete(string path, ExpectedFile expected);

    /// <summary>
    /// Finds a file in the recycle bin of the drive <paramref name="folder"/> is on. Null if it is
    /// not there any more, or if it has no stable id to recognize it by.
    /// </summary>
    RecycledFile? FindRecycled(string folder, ExpectedFile expected);

    /// <summary>Moves a file out of the recycle bin; the rules of <see cref="Move"/> apply.</summary>
    void Restore(RecycledFile recycled, string target, ExpectedFile expected);
}

public static class FileOperations
{
    public static IFileOperations ForCurrentOs() =>
        OperatingSystem.IsWindows() ? new WindowsFileOperations() : new LinuxFileOperations();
}
