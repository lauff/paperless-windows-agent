using Microsoft.Extensions.Logging;

namespace PaperlessAgent.Core;

/// <summary>
/// Source-generated log messages. Messages contain paths and ids, never tokens or file contents.
/// </summary>
internal static partial class Log
{
    [LoggerMessage(1001, LogLevel.Error, "Hashing round failed")]
    public static partial void HashingRoundFailed(ILogger logger, Exception exception);

    [LoggerMessage(1002, LogLevel.Warning, "Cannot hash {Path} in share {Share}: {Error}")]
    public static partial void CannotHash(ILogger logger, string path, string share, string error);

    [LoggerMessage(1101, LogLevel.Information, "Scan of share {Share}: {Created} created, {Modified} modified, {Moved} moved, {Deleted} deleted, {Unchanged} unchanged")]
    public static partial void ScanFinished(ILogger logger, string share, int created, int modified, int moved, int deleted, int unchanged);

    [LoggerMessage(1102, LogLevel.Warning, "Share {Share} is not available: {Error}")]
    public static partial void ShareUnavailable(ILogger logger, string share, string error);

    [LoggerMessage(1103, LogLevel.Error, "Indexing share {Share} failed")]
    public static partial void IndexingFailed(ILogger logger, string share, Exception exception);

    [LoggerMessage(1104, LogLevel.Warning, "Watcher for share {Share} could not be started: {Error}")]
    public static partial void WatcherFailed(ILogger logger, string share, string error);
}
