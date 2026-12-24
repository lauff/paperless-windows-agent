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
/// Handles <c>move</c>, <c>delete</c>, <c>restore</c> and <c>purge</c>, the only requests that change an
/// existing file, and <c>find_deleted</c>. The mode
/// of the share is checked here, whatever the server believes it to be. Only a file that is still
/// the one the server knows (ID, size, time) is changed, and no file is ever replaced.
/// </summary>
public sealed class FileOperationHandler : IDisposable
{
    private const int RetryAfterSeconds = 60;

    private readonly IShareModes _modes;
    private readonly IFileOperations _files;
    private readonly TrashFolder? _trash;
    private readonly CreatedFiles _created;
    private readonly ScanOptions _options;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private int _active;

    public FileOperationHandler(IShareModes modes, IFileOperations? files = null, CreatedFiles? created = null, ScanOptions? options = null, ILogger? logger = null, ITrashSettings? trash = null, IFileIdentityProvider? identity = null)
    {
        _modes = modes;
        _files = files ?? FileOperations.ForCurrentOs();
        _trash = trash is null ? null : new TrashFolder(trash, _files, identity ?? FileIdentityProviders.ForCurrentOs());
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
        var name = RequireName(request.Name);
        return RunAsync(
            () =>
            {
                Require(share, ShareMode.MoveRename);
                Require(target, share.ShareId == target.ShareId ? ShareMode.MoveRename : ShareMode.UploadOnly);
                var destination = PutInto(target, request.Folder, name, to => _files.Move(source, to, expected));
                Log.FileMoved(_logger, SharePath.ToProtocol(share.FullRoot, source), share.ShareId, SharePath.ToProtocol(target.FullRoot, destination), target.ShareId);
                return destination;
            },
            cancellationToken);
    }

    /// <returns>Where the file is now (<see cref="DeleteResultBody"/>).</returns>
    internal Task<DeleteResultBody> DeleteAsync(IndexedShare share, string path, DeleteRequest request, CancellationToken cancellationToken)
    {
        var expected = Expected(request.FileId, request.Size, request.Modified);
        var undo = request.Reason == DeleteReason.UndoUpload;
        var needed = request.Reason switch
        {
            DeleteReason.Moved or DeleteReason.Identical => ShareMode.MoveRename,
            DeleteReason.UndoUpload => ShareMode.UploadOnly,
            DeleteReason.Document => ShareMode.MoveRenameDelete,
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

                var result = Remove(share, path, expected, request.Reason!);
                Log.FileRemoved(_logger, SharePath.ToProtocol(share.FullRoot, path), share.ShareId, request.Reason!, result.Location!);
                return result;
            },
            cancellationToken);
    }

    /// <summary>
    /// Recycle bin first, then the trash folder. Deleting for good is left for a file whose content
    /// is known to exist elsewhere, an upload that is taken back, and drives without a recycle bin
    /// if the user switched the trash folder off.
    /// </summary>
    private DeleteResultBody Remove(IndexedShare share, string path, ExpectedFile expected, string reason)
    {
        if (reason != DeleteReason.UndoUpload && _files.TryRecycle(path, expected))
        {
            return new DeleteResultBody { Location = DeleteResultBody.RecycleBin };
        }

        if (reason is DeleteReason.Document or DeleteReason.Identical && _trash is { IsEnabled: true })
        {
            return InTrash(_trash.Put(share, path, expected));
        }

        if (reason == DeleteReason.Document && _files.HasRecycleBin(path))
        {
            throw new RequestFailedException(ErrorCode.Refused, "Windows would not keep this file in the Recycle Bin, e.g. because it is too large, and there is no trash folder.");
        }

        _files.Delete(path, expected);
        return new DeleteResultBody { Location = DeleteResultBody.Deleted };
    }

    /// <summary>Where a file is that was deleted at <paramref name="path"/>.</summary>
    internal Task<DeleteResultBody> FindDeletedAsync(IndexedShare share, string path, FindDeletedRequest request, CancellationToken cancellationToken)
    {
        var expected = Expected(request.FileId, request.Size, request.Modified);
        return RunAsync(
            () => FindRecycled(share, expected) is not null
                ? new DeleteResultBody { Location = DeleteResultBody.RecycleBin }
                : _trash?.Find(share, path, expected) is { } trashed ? InTrash(trashed) : new DeleteResultBody { Location = null },
            cancellationToken);
    }

    /// <summary>Puts a deleted file back into the share it came from.</summary>
    /// <returns>The native path of the file at its new place.</returns>
    internal Task<string> RestoreAsync(IndexedShare share, RestoreRequest request, CancellationToken cancellationToken)
    {
        var expected = Expected(request.FileId, request.Size, request.Modified);
        var name = RequireName(request.Name);
        return RunAsync(
            () =>
            {
                Require(share, ShareMode.MoveRename);
                Action<string> move;
                if (request.TrashPath is null)
                {
                    var recycled = FindRecycled(share, expected) ?? throw new RequestFailedException(ErrorCode.NotFound, "The file is not in the Recycle Bin any more.");
                    move = to => _files.Restore(recycled, to, expected);
                }
                else
                {
                    var trash = RequireTrash();
                    var trashed = trash.Locate(share, request.TrashPath, expected);
                    move = to => trash.Restore(trashed, to, expected);
                }

                var destination = PutInto(share, request.Folder, name, move);
                Log.FileRestored(_logger, SharePath.ToProtocol(share.FullRoot, destination), share.ShareId, request.TrashPath is null ? DeleteResultBody.RecycleBin : DeleteResultBody.TrashFolder);
                return destination;
            },
            cancellationToken);
    }

    /// <summary>Deletes a file of this share from the trash folder for good.</summary>
    internal Task PurgeAsync(IndexedShare share, PurgeRequest request, CancellationToken cancellationToken)
    {
        var expected = Expected(request.FileId, request.Size, request.Modified);
        var trashPath = request.TrashPath ?? throw new RequestFailedException(ErrorCode.InvalidRequest, "trash_path is required.");
        return RunAsync(
            () =>
            {
                Require(share, ShareMode.MoveRename);
                var trash = RequireTrash();
                trash.Purge(trash.Locate(share, trashPath, expected), expected);
                Log.FilePurged(_logger, trashPath);
                return true;
            },
            cancellationToken);
    }

    public void Dispose() => _oneAtATime.Dispose();

    private TrashFolder RequireTrash() =>
        _trash ?? throw new RequestFailedException(ErrorCode.NotFound, "There is no trash folder.");

    /// <summary>A file in the recycle bin that was deleted in this share.</summary>
    private RecycledFile? FindRecycled(IndexedShare share, ExpectedFile expected)
    {
        var comparison = share.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return _files.FindRecycled(share.FullRoot, expected) is { } recycled
               && recycled.OriginalPath.StartsWith(Path.TrimEndingDirectorySeparator(share.FullRoot) + Path.DirectorySeparatorChar, comparison)
            ? recycled
            : null;
    }

    private static DeleteResultBody InTrash(TrashedFile trashed) => new()
    {
        Location = DeleteResultBody.TrashFolder,
        TrashPath = trashed.TrashPath,
        FileId = trashed.File.FileId,
        Size = trashed.File.Size,
        Modified = trashed.File.Modified,
    };

    private static string RequireName(string? name) =>
        string.IsNullOrEmpty(name) || name.Contains('/', StringComparison.Ordinal) || name.Contains('\\', StringComparison.Ordinal)
            ? throw new RequestFailedException(ErrorCode.InvalidRequest, "name must be a single file name.")
            : name;

    /// <summary>Checks the target, creates missing folders and removes them again if <paramref name="move"/> fails.</summary>
    /// <returns>The native path of the target.</returns>
    private string PutInto(IndexedShare target, string? folderPath, string name, Action<string> move)
    {
        var root = Path.TrimEndingDirectorySeparator(target.FullRoot);
        if (!Directory.Exists(root))
        {
            throw new RequestFailedException(ErrorCode.Busy, "The shared folder is not available.", RetryAfterSeconds);
        }

        var folder = TargetFolder.Resolve(root, folderPath, out var invalid, _options);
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
            move(destination);
            folders.Clear();
        }
        finally
        {
            RemoveFolders(folders);
        }

        return destination;
    }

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
        catch (IOException ex) when (UploadHandler.IsDiskFull(ex))
        {
            throw new RequestFailedException(ErrorCode.NoSpace, ex.Message, RetryAfterSeconds);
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
