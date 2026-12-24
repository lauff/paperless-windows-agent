using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Indexing;
using PaperlessAgent.Core.Paths;
using PaperlessAgent.Core.Platform;
using PaperlessAgent.Core.Protocol;

namespace PaperlessAgent.Core.Handlers;

/// <summary>The mode the user selected for a share.</summary>
public interface IShareModes
{
    ShareMode GetMode(string shareId);
}

/// <summary>
/// Handles <c>move</c> and <c>delete</c>, the only requests that change an existing file. The mode
/// of the share is checked here, whatever the server believes it to be. Only a file that is still
/// the one the server knows (ID, size, time) is changed, and no file is ever replaced.
/// </summary>
public sealed class FileOperationHandler : IDisposable
{
    private const int RetryAfterSeconds = 60;

    private readonly IShareModes _modes;
    private readonly IFileOperations _files;
    private readonly CreatedFiles _created;
    private readonly ScanOptions _options;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private int _active;

    public FileOperationHandler(IShareModes modes, IFileOperations? files = null, CreatedFiles? created = null, ScanOptions? options = null, ILogger? logger = null)
    {
        _modes = modes;
        _files = files ?? FileOperations.ForCurrentOs();
        _created = created ?? new CreatedFiles();
        _options = options ?? new ScanOptions();
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Operations that run or wait.</summary>
    public int Active => Volatile.Read(ref _active);

    /// <summary>Moves <paramref name="source"/> into a folder of <paramref name="target"/>, which may be the same share.</summary>
    /// <returns>The native path of the file at its new place.</returns>
    internal Task<string> MoveAsync(IndexedShare share, string source, IndexedShare target, MoveRequest request, CancellationToken cancellationToken)
    {
        var expected = Expected(request.FileId, request.Size, request.Modified);
        var name = request.Name;
        if (string.IsNullOrEmpty(name) || name.Contains('/', StringComparison.Ordinal) || name.Contains('\\', StringComparison.Ordinal))
        {
            throw new RequestFailedException(ErrorCode.InvalidRequest, "name must be a single file name.");
        }

        return RunAsync(
            () =>
            {
                Require(share, ShareMode.MoveRename);
                Require(target, share.ShareId == target.ShareId ? ShareMode.MoveRename : ShareMode.UploadOnly);
                var root = Path.TrimEndingDirectorySeparator(target.FullRoot);
                if (!Directory.Exists(root))
                {
                    throw new RequestFailedException(ErrorCode.Busy, "The shared folder is not available.", RetryAfterSeconds);
                }

                var folder = TargetFolder.Resolve(root, request.Folder, out var invalid, _options);
                if (invalid)
                {
                    throw new RequestFailedException(ErrorCode.InvalidRequest, "Invalid folder.");
                }

                if (folder is null
                    || name.StartsWith(FileFilter.UploadTempPrefix, StringComparison.OrdinalIgnoreCase)
                    || SharePath.TryResolve(folder, "/" + name, out var destination) != PathRejection.None)
                {
                    throw new RequestFailedException(ErrorCode.Refused, "The agent cannot put a file with this name in this folder.");
                }

                var folders = new List<string>();
                try
                {
                    TargetFolder.Create(root, folder, folders);
                    _files.Move(source, destination, expected);
                    folders.Clear();
                }
                finally
                {
                    RemoveFolders(folders);
                }

                Log.FileMoved(_logger, SharePath.ToProtocol(share.FullRoot, source), share.ShareId, SharePath.ToProtocol(target.FullRoot, destination), target.ShareId);
                return destination;
            },
            cancellationToken);
    }

    /// <returns>Where the file is now (<see cref="DeleteResultBody"/>).</returns>
    internal Task<string> DeleteAsync(IndexedShare share, string path, DeleteRequest request, CancellationToken cancellationToken)
    {
        var expected = Expected(request.FileId, request.Size, request.Modified);
        var undo = request.Reason == DeleteReason.UndoUpload;
        var needed = request.Reason switch
        {
            DeleteReason.Moved => ShareMode.MoveRename,
            DeleteReason.UndoUpload => ShareMode.UploadOnly,
            DeleteReason.Document => throw new RequestFailedException(ErrorCode.ModeNotAllowed, "This version of the agent does not delete documents."),
            _ => throw new RequestFailedException(ErrorCode.InvalidRequest, "Unknown reason."),
        };

        return RunAsync(
            () =>
            {
                Require(share, needed);
                if (undo)
                {
                    var created = _created.Find(path) ?? throw new RequestFailedException(ErrorCode.Refused, "This file was not created by an upload of this agent.");
                    if (created.FileId != expected.FileId || !created.HasSameContent(expected.Size, expected.Modified.UtcDateTime))
                    {
                        throw new RequestFailedException(ErrorCode.Changed, "The file was changed after the upload.");
                    }
                }

                var recycled = _files.Delete(path, expected, recycle: !undo);
                var location = recycled ? DeleteResultBody.RecycleBin : DeleteResultBody.Deleted;
                Log.FileRemoved(_logger, SharePath.ToProtocol(share.FullRoot, path), share.ShareId, request.Reason!, location);
                return location;
            },
            cancellationToken);
    }

    public void Dispose() => _oneAtATime.Dispose();

    private void Require(IndexedShare share, ShareMode needed)
    {
        if (_modes.GetMode(share.ShareId) < needed)
        {
            throw new RequestFailedException(ErrorCode.ModeNotAllowed, "The mode of this folder does not allow it.");
        }
    }

    private static ExpectedFile Expected(string? fileId, long? size, DateTimeOffset? modified) =>
        size is { } s && modified is { } m
            ? new ExpectedFile(fileId, s, m)
            : throw new RequestFailedException(ErrorCode.InvalidRequest, "size and modified are required.");

    /// <summary>One operation at a time. Once started, it is finished even if the connection is lost.</summary>
    private async Task<T> RunAsync<T>(Func<T> operation, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _active);
        try
        {
            await _oneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return operation();
            }
            finally
            {
                _oneAtATime.Release();
            }
        }
        catch (FileOperationException ex)
        {
            throw Translate(ex);
        }
        catch (UnauthorizedAccessException)
        {
            throw new RequestFailedException(ErrorCode.AccessDenied, "Windows denied access to the folder.");
        }
        catch (IOException ex)
        {
            throw new RequestFailedException(ErrorCode.Busy, ex.Message, RetryAfterSeconds);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    private static RequestFailedException Translate(FileOperationException ex) => ex.Error switch
    {
        FileOperationError.NotFound => new RequestFailedException(ErrorCode.NotFound, ex.Message),
        FileOperationError.Changed => new RequestFailedException(ErrorCode.Changed, ex.Message),
        FileOperationError.NameTaken => new RequestFailedException(ErrorCode.NameTaken, ex.Message),
        FileOperationError.Locked => new RequestFailedException(ErrorCode.Locked, ex.Message),
        FileOperationError.OtherVolume => new RequestFailedException(ErrorCode.OtherVolume, ex.Message),
        FileOperationError.AccessDenied => new RequestFailedException(ErrorCode.AccessDenied, ex.Message),
        FileOperationError.Refused => new RequestFailedException(ErrorCode.Refused, ex.Message),
        _ => new RequestFailedException(ErrorCode.Busy, ex.Message, RetryAfterSeconds),
    };

    private void RemoveFolders(List<string> folders)
    {
        try
        {
            TargetFolder.Remove(folders);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.FolderCleanupFailed(_logger, ex.Message);
        }
    }
}

/// <summary>A request is answered with this error.</summary>
internal sealed class RequestFailedException(string code, string message, int? retryAfter = null) : Exception(message)
{
    public string Code { get; } = code;

    public int? RetryAfter { get; } = retryAfter;
}
