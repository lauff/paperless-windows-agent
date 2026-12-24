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

    [LoggerMessage(1201, LogLevel.Warning, "Protocol violation: {Error}")]
    public static partial void ProtocolViolation(ILogger logger, string error);

    [LoggerMessage(1202, LogLevel.Error, "Request {Type} failed")]
    public static partial void RequestFailed(ILogger logger, string type, Exception exception);

    [LoggerMessage(1203, LogLevel.Warning, "No message from the server for three heartbeat intervals; reconnecting")]
    public static partial void ConnectionStale(ILogger logger);

    [LoggerMessage(1204, LogLevel.Information, "Connected to {Url}")]
    public static partial void Connected(ILogger logger, Uri url);

    [LoggerMessage(1205, LogLevel.Warning, "Connection to {Url} ended (close {Code} {Description}): {Error}; retry in {Delay}")]
    public static partial void Disconnected(ILogger logger, Uri url, int? code, string? description, string? error, TimeSpan delay);

    [LoggerMessage(1206, LogLevel.Warning, "Server rejected the device token; pairing required")]
    public static partial void Unauthorized(ILogger logger);

    [LoggerMessage(1207, LogLevel.Warning, "Server requires a newer protocol version; update required")]
    public static partial void UpdateRequired(ILogger logger);

    [LoggerMessage(1301, LogLevel.Information, "Upload created {Path} ({Bytes} bytes)")]
    public static partial void UploadCreated(ILogger logger, string path, long bytes);

    [LoggerMessage(1302, LogLevel.Warning, "Upload cleanup failed for {Path}: {Error}")]
    public static partial void UploadCleanupFailed(ILogger logger, string path, string error);

    [LoggerMessage(1303, LogLevel.Information, "Moved {Path} in share {Share} to {NewPath} in share {NewShare}")]
    public static partial void FileMoved(ILogger logger, string path, string share, string newPath, string newShare);

    [LoggerMessage(1304, LogLevel.Information, "Removed {Path} in share {Share} ({Reason}): {Location}")]
    public static partial void FileRemoved(ILogger logger, string path, string share, string reason, string location);

    [LoggerMessage(1305, LogLevel.Warning, "Could not remove an unused new folder: {Error}")]
    public static partial void FolderCleanupFailed(ILogger logger, string error);

    [LoggerMessage(1308, LogLevel.Information, "Restored {Path} in share {Share} from the {Location}")]
    public static partial void FileRestored(ILogger logger, string path, string share, string location);

    [LoggerMessage(1309, LogLevel.Information, "Deleted {Path} from the trash folder for good")]
    public static partial void FilePurged(ILogger logger, string path);

    [LoggerMessage(1306, LogLevel.Information, "Took over mode {Mode} for share {Share} from the server")]
    public static partial void ModeTakenOver(ILogger logger, string mode, string share);

    [LoggerMessage(1307, LogLevel.Warning, "Could not store the modes taken over from the server: {Error}")]
    public static partial void ModeNotStored(ILogger logger, string error);

    [LoggerMessage(1208, LogLevel.Warning, "Server rejected the rotated token; retrying with the previous token")]
    public static partial void TokenFallback(ILogger logger);

    [LoggerMessage(1209, LogLevel.Warning, "Rescan after resume failed: {Error}")]
    public static partial void ResumeRescanFailed(ILogger logger, string error);

    [LoggerMessage(1401, LogLevel.Information, "Update check: installed {Current}, latest {Latest}")]
    public static partial void UpdateChecked(ILogger logger, string current, string latest);

    [LoggerMessage(1402, LogLevel.Information, "Update {Version} available; not installed automatically: {Reason}")]
    public static partial void UpdateAvailable(ILogger logger, string version, string reason);

    [LoggerMessage(1403, LogLevel.Information, "Update {Version} downloaded and verified; waiting until no transfer runs")]
    public static partial void UpdateReady(ILogger logger, string version);

    [LoggerMessage(1404, LogLevel.Information, "Installing update {Version}")]
    public static partial void UpdateInstalling(ILogger logger, string version);

    [LoggerMessage(1405, LogLevel.Warning, "Update {Version} failed: {Error}")]
    public static partial void UpdateFailed(ILogger logger, string? version, string error);
}
