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

/// <summary>
/// The only operations that change an existing file. Both compare the file with the expected one
/// and throw <see cref="FileOperationException"/> without having changed anything.
/// </summary>
public interface IFileOperations
{
    /// <summary>
    /// Moves or renames a file in one step. Never replaces a file and never copies: a target on
    /// another volume is <see cref="FileOperationError.OtherVolume"/>.
    /// </summary>
    void Move(string source, string target, ExpectedFile expected);

    /// <summary>
    /// Removes a file, with <paramref name="recycle"/> into the recycle bin if the drive has one
    /// that takes the file. Returns whether it is in the recycle bin.
    /// </summary>
    bool Delete(string path, ExpectedFile expected, bool recycle);
}

public static class FileOperations
{
    public static IFileOperations ForCurrentOs() =>
        OperatingSystem.IsWindows() ? new WindowsFileOperations() : new LinuxFileOperations();
}
