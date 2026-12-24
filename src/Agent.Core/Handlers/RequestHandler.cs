using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using PaperlessAgent.Core.Indexing;
using PaperlessAgent.Core.Paths;
using PaperlessAgent.Core.Platform;
using PaperlessAgent.Core.Protocol;

namespace PaperlessAgent.Core.Handlers;

/// <summary>Which shares the server may access right now.</summary>
public interface IShareAccess
{
    /// <summary>The share if it exists locally and the server enabled it; else null.</summary>
    IndexedShare? GetServableShare(string shareId);
}

/// <summary>
/// Answers the server's read requests: <c>list</c>, <c>changes</c>, <c>stat</c>, <c>list_folder</c>
/// and <c>download</c>. Routes <c>upload</c> to <see cref="UploadHandler"/>, <c>move</c> and
/// <c>delete</c> to <see cref="FileOperationHandler"/>.
/// Every path is resolved against the share root and checked (traversal, ADS, device names,
/// reparse points, hidden/placeholder files). Files are opened read-only with full sharing.
/// Nothing is written here.
/// </summary>
public sealed class RequestHandler
{
    private readonly IndexDatabase _index;
    private readonly IShareAccess _shares;
    private readonly IFileIdentityProvider _identity;
    private readonly ScanOptions _options;
    private readonly ConcurrentDictionary<string, ActiveStream> _streams = new(StringComparer.Ordinal);

    public RequestHandler(IndexDatabase index, IShareAccess shares, IFileIdentityProvider identity, ScanOptions? options = null, int maxParallelStreams = 4, UploadHandler? uploads = null, BandwidthLimiter? limiter = null, FileOperationHandler? operations = null)
    {
        Uploads = uploads;
        Operations = operations;
        Limiter = limiter ?? BandwidthLimiter.Unlimited;
        _index = index;
        _shares = shares;
        _identity = identity;
        _options = options ?? new ScanOptions();
        MaxParallelStreams = maxParallelStreams;
    }

    public int MaxParallelStreams { get; }

    /// <summary>Handles <c>upload</c>; null = uploads are refused with <c>upload_not_allowed</c>.</summary>
    public UploadHandler? Uploads { get; }

    /// <summary>Handles <c>move</c>, <c>delete</c>, <c>restore</c> and <c>purge</c>; null = all are refused.</summary>
    public FileOperationHandler? Operations { get; }

    /// <summary>Rate limit for download data (shared with uploads).</summary>
    public BandwidthLimiter Limiter { get; }

    /// <summary>When true, only <c>stat</c>, <c>list_folder</c> and transfers work; the rest gets <c>busy</c>.</summary>
    public bool Paused { get; set; }

    public int ActiveStreams => _streams.Count;

    public static bool IsRequest(string type) =>
        type is MessageType.List or MessageType.Changes or MessageType.Stat or MessageType.Download or MessageType.Upload
            or MessageType.ListFolder or MessageType.Move or MessageType.Delete
            or MessageType.FindDeleted or MessageType.Restore or MessageType.Purge;

    public async Task HandleAsync(Envelope request, IProtocolSender sender, CancellationToken cancellationToken)
    {
        try
        {
            switch (request.Type)
            {
                case MessageType.List:
                    await HandleListAsync(request, Parse(request, ProtocolJsonContext.Default.ListRequest), sender, cancellationToken).ConfigureAwait(false);
                    break;
                case MessageType.Changes:
                    await HandleChangesAsync(request, Parse(request, ProtocolJsonContext.Default.ChangesRequest), sender, cancellationToken).ConfigureAwait(false);
                    break;
                case MessageType.Stat:
                    await HandleStatAsync(request, Parse(request, ProtocolJsonContext.Default.StatRequest), sender, cancellationToken).ConfigureAwait(false);
                    break;
                case MessageType.Download:
                    await HandleDownloadAsync(request, Parse(request, ProtocolJsonContext.Default.DownloadRequest), sender, cancellationToken).ConfigureAwait(false);
                    break;
                case MessageType.Upload when Uploads is not null:
                    await Uploads.HandleAsync(request, Parse(request, ProtocolJsonContext.Default.UploadRequest), sender, cancellationToken).ConfigureAwait(false);
                    break;
                case MessageType.Upload:
                    await sender.SendErrorAsync(request.Id, ErrorCode.UploadNotAllowed, "Uploads are not supported by this agent.", cancellationToken: cancellationToken).ConfigureAwait(false);
                    break;
                case MessageType.ListFolder:
                    await HandleListFolderAsync(request, Parse(request, ProtocolJsonContext.Default.ListFolderRequest), sender, cancellationToken).ConfigureAwait(false);
                    break;
                case MessageType.Move:
                    await HandleMoveAsync(request, Parse(request, ProtocolJsonContext.Default.MoveRequest), sender, cancellationToken).ConfigureAwait(false);
                    break;
                case MessageType.Delete:
                    await HandleDeleteAsync(request, Parse(request, ProtocolJsonContext.Default.DeleteRequest), sender, cancellationToken).ConfigureAwait(false);
                    break;
                case MessageType.FindDeleted:
                    await HandleFindDeletedAsync(request, Parse(request, ProtocolJsonContext.Default.FindDeletedRequest), sender, cancellationToken).ConfigureAwait(false);
                    break;
                case MessageType.Restore:
                    await HandleRestoreAsync(request, Parse(request, ProtocolJsonContext.Default.RestoreRequest), sender, cancellationToken).ConfigureAwait(false);
                    break;
                case MessageType.Purge:
                    await HandlePurgeAsync(request, Parse(request, ProtocolJsonContext.Default.PurgeRequest), sender, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    await sender.SendErrorAsync(request.Id, ErrorCode.InvalidRequest, $"Unknown request '{request.Type}'.", cancellationToken: cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
        catch (InvalidRequestException ex)
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.InvalidRequest, ex.Message, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RequestFailedException ex)
        {
            await sender.SendErrorAsync(request.Id, ex.Code, ex.Message, ex.RetryAfter, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Routes <c>stream_credit</c>.</summary>
    public void OnCredit(StreamCreditBody credit)
    {
        if (_streams.TryGetValue(credit.StreamId, out var stream))
        {
            stream.Credit.Grant(credit.Bytes);
        }
    }

    /// <summary>Routes a binary frame (upload data). Returns false if no stream owns it.</summary>
    public bool OnBinary(byte[] frame) => Uploads?.OnBinary(frame) ?? false;

    /// <summary>Routes <c>stream_end</c> from the server (end of upload data).</summary>
    public bool OnStreamEnd(Envelope message) => Uploads?.OnStreamEnd(message) ?? false;

    /// <summary>Routes <c>stream_cancel</c>: closes the file handle immediately.</summary>
    public void OnCancel(StreamCancelBody cancel)
    {
        if (Uploads?.OnCancel(cancel) == true)
        {
            return;
        }

        if (_streams.TryGetValue(cancel.StreamId, out var stream))
        {
            stream.Cancel();
        }
    }

    /// <summary>Cancels all streams (connection lost).</summary>
    public void CancelAll()
    {
        Uploads?.CancelAll();
        foreach (var stream in _streams.Values)
        {
            stream.Cancel();
        }
    }

    private async Task HandleListAsync(Envelope request, ListRequest body, IProtocolSender sender, CancellationToken ct)
    {
        if (Paused)
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.Busy, "Agent is paused.", 60, ct).ConfigureAwait(false);
            return;
        }

        var share = RequireShare(body.ShareId);
        if (share is null)
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.ShareUnknown, "Share is unknown or not enabled.", cancellationToken: ct).ConfigureAwait(false);
            return;
        }

        ListPage page;
        try
        {
            page = _index.List(share.ShareId, body.PageToken, body.PageSize ?? 1000);
        }
        catch (FormatException)
        {
            throw new InvalidRequestException("Invalid page_token.");
        }
        catch (KeyNotFoundException)
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.ShareUnknown, "Share is not indexed.", cancellationToken: ct).ConfigureAwait(false);
            return;
        }

        await sender.SendAsync(
            MessageType.ListResult,
            new ListResultBody { Items = page.Items, PageToken = page.PageToken, Cursor = page.Cursor },
            ProtocolJsonContext.Default.ListResultBody,
            request.Id,
            cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task HandleChangesAsync(Envelope request, ChangesRequest body, IProtocolSender sender, CancellationToken ct)
    {
        if (Paused)
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.Busy, "Agent is paused.", 60, ct).ConfigureAwait(false);
            return;
        }

        var share = RequireShare(body.ShareId);
        if (share is null)
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.ShareUnknown, "Share is unknown or not enabled.", cancellationToken: ct).ConfigureAwait(false);
            return;
        }

        var page = _index.GetChanges(share.ShareId, body.Cursor, body.Limit ?? 1000);
        await sender.SendAsync(
            MessageType.ChangesResult,
            new ChangesResultBody { Changes = page.Changes, Cursor = page.Cursor, HasMore = page.HasMore, Reset = page.Reset },
            ProtocolJsonContext.Default.ChangesResultBody,
            request.Id,
            cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task HandleStatAsync(Envelope request, StatRequest body, IProtocolSender sender, CancellationToken ct)
    {
        var resolved = await ResolveAsync(request, body.ShareId, body.Path, sender, ct).ConfigureAwait(false);
        if (resolved is null)
        {
            return;
        }

        var (share, native) = resolved.Value;
        var item = DescribeFile(share, native);
        if (item is not null && body.FileId is not null && item.FileId is not null && item.FileId != body.FileId)
        {
            item = null;
        }

        await sender.SendAsync(
            MessageType.StatResult,
            new StatResultBody { Exists = item is not null, Item = item },
            ProtocolJsonContext.Default.StatResultBody,
            request.Id,
            cancellationToken: ct).ConfigureAwait(false);
    }

    /// <summary>The files directly in a folder, read from disk. A missing folder has none.</summary>
    private async Task HandleListFolderAsync(Envelope request, ListFolderRequest body, IProtocolSender sender, CancellationToken ct)
    {
        var share = RequireShare(body.ShareId) ?? throw new RequestFailedException(ErrorCode.ShareUnknown, "Share is unknown or not enabled.");
        var folder = TargetFolder.Resolve(Path.TrimEndingDirectorySeparator(share.FullRoot), body.Folder, out var invalid, _options);
        if (folder is null)
        {
            throw invalid
                ? new InvalidRequestException("Invalid folder.")
                : new RequestFailedException(ErrorCode.OutsideShare, "The folder is not served.");
        }

        var pageSize = Math.Clamp(body.PageSize ?? 1000, 1, 1000);
        List<string> names;
        try
        {
            names = Directory.EnumerateFiles(folder)
                .Select(p => Path.GetFileName(p)!)
                .Where(n => body.PageToken is null || string.CompareOrdinal(n, body.PageToken) > 0)
                .Order(StringComparer.Ordinal)
                .Take(pageSize + 1)
                .ToList();
        }
        catch (DirectoryNotFoundException)
        {
            if (!Directory.Exists(share.FullRoot))
            {
                throw new RequestFailedException(ErrorCode.Busy, "The shared folder is not available.", 60);
            }

            names = [];
        }
        catch (UnauthorizedAccessException)
        {
            throw new RequestFailedException(ErrorCode.AccessDenied, "Windows denied access to the folder.");
        }
        catch (IOException ex)
        {
            throw new RequestFailedException(ErrorCode.Busy, ex.Message, 60);
        }

        var hasMore = names.Count > pageSize;
        var page = names.Take(pageSize).ToList();
        await sender.SendAsync(
            MessageType.ListFolderResult,
            new ListFolderResultBody
            {
                Items = page.Select(n => DescribeFile(share, Path.Combine(folder, n))).OfType<Item>().ToList(),
                PageToken = hasMore ? page[^1] : null,
            },
            ProtocolJsonContext.Default.ListFolderResultBody,
            request.Id,
            cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task HandleMoveAsync(Envelope request, MoveRequest body, IProtocolSender sender, CancellationToken ct)
    {
        var operations = RequireOperations();
        if (await ResolveAsync(request, body.ShareId, body.Path, sender, ct).ConfigureAwait(false) is not var (share, native))
        {
            return;
        }

        var target = body.TargetShareId is null
            ? share
            : RequireShare(body.TargetShareId) ?? throw new RequestFailedException(ErrorCode.ShareUnknown, "The target share is unknown or not enabled.");
        // Hashes are known for the old path only; the content does not change.
        var before = DescribeFile(share, native) ?? throw new RequestFailedException(ErrorCode.NotFound, "File not found.");
        var moved = await operations.MoveAsync(share, native, target, body, ct).ConfigureAwait(false);
        var item = before with { Path = SharePath.ToProtocol(target.FullRoot, moved) };
        await sender.SendAsync(
            MessageType.MoveResult,
            new MoveResultBody { Path = item.Path, Item = item },
            ProtocolJsonContext.Default.MoveResultBody,
            request.Id,
            cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task HandleDeleteAsync(Envelope request, DeleteRequest body, IProtocolSender sender, CancellationToken ct)
    {
        var operations = RequireOperations();
        if (await ResolveAsync(request, body.ShareId, body.Path, sender, ct).ConfigureAwait(false) is not var (share, native))
        {
            return;
        }

        if (DescribeFile(share, native) is null)
        {
            throw new RequestFailedException(ErrorCode.NotFound, "File not found.");
        }

        var result = await operations.DeleteAsync(share, native, body, ct).ConfigureAwait(false);
        await sender.SendAsync(
            MessageType.DeleteResult,
            result,
            ProtocolJsonContext.Default.DeleteResultBody,
            request.Id,
            cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task HandleFindDeletedAsync(Envelope request, FindDeletedRequest body, IProtocolSender sender, CancellationToken ct)
    {
        var operations = RequireOperations();
        if (await ResolveAsync(request, body.ShareId, body.Path, sender, ct, mayBeGone: true).ConfigureAwait(false) is not var (share, native))
        {
            return;
        }

        var result = await operations.FindDeletedAsync(share, native, body, ct).ConfigureAwait(false);
        await sender.SendAsync(
            MessageType.FindDeletedResult,
            result,
            ProtocolJsonContext.Default.DeleteResultBody,
            request.Id,
            cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task HandleRestoreAsync(Envelope request, RestoreRequest body, IProtocolSender sender, CancellationToken ct)
    {
        var operations = RequireOperations();
        var share = RequireShare(body.ShareId) ?? throw new RequestFailedException(ErrorCode.ShareUnknown, "Share is unknown or not enabled.");
        var restored = await operations.RestoreAsync(share, body, ct).ConfigureAwait(false);
        var item = DescribeFile(share, restored) ?? throw new RequestFailedException(ErrorCode.NotFound, "The restored file is gone again.");
        await sender.SendAsync(
            MessageType.RestoreResult,
            new MoveResultBody { Path = item.Path, Item = item },
            ProtocolJsonContext.Default.MoveResultBody,
            request.Id,
            cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task HandlePurgeAsync(Envelope request, PurgeRequest body, IProtocolSender sender, CancellationToken ct)
    {
        var operations = RequireOperations();
        var share = RequireShare(body.ShareId) ?? throw new RequestFailedException(ErrorCode.ShareUnknown, "Share is unknown or not enabled.");
        await operations.PurgeAsync(share, body, ct).ConfigureAwait(false);
        await sender.SendAsync(
            MessageType.PurgeResult,
            new EmptyBody(),
            ProtocolJsonContext.Default.EmptyBody,
            request.Id,
            cancellationToken: ct).ConfigureAwait(false);
    }

    private FileOperationHandler RequireOperations()
    {
        if (Operations is null)
        {
            throw new RequestFailedException(ErrorCode.ModeNotAllowed, "This agent does not change files.");
        }

        return Paused ? throw new RequestFailedException(ErrorCode.Busy, "Agent is paused.", 60) : Operations;
    }

    private async Task HandleDownloadAsync(Envelope request, DownloadRequest body, IProtocolSender sender, CancellationToken ct)
    {
        if (!Guid.TryParse(request.Id, out var streamId))
        {
            throw new InvalidRequestException("Download id must be a UUID.");
        }

        var resolved = await ResolveAsync(request, body.ShareId, body.Path, sender, ct).ConfigureAwait(false);
        if (resolved is null)
        {
            return;
        }

        var (share, native) = resolved.Value;
        using var stream = new ActiveStream(ct);
        if (!TryRegister(request.Id, stream))
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.Busy, "Too many parallel streams.", 5, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await DownloadAsync(request, body, share, native, streamId, stream, sender).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stream.Token.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // stream_cancel from the server: no final message.
        }
        finally
        {
            _streams.TryRemove(request.Id, out _);
        }
    }

    private bool TryRegister(string id, ActiveStream stream)
    {
        lock (_streams)
        {
            if (_streams.Count >= MaxParallelStreams)
            {
                return false;
            }

            return _streams.TryAdd(id, stream);
        }
    }

    private async Task DownloadAsync(Envelope request, DownloadRequest body, IndexedShare share, string native, Guid streamId, ActiveStream stream, IProtocolSender sender)
    {
        var token = stream.Token;
        var item = DescribeFile(share, native);
        if (item is null || (body.FileId is not null && item.FileId is not null && item.FileId != body.FileId))
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.NotFound, "File not found.", cancellationToken: token).ConfigureAwait(false);
            return;
        }

        FileStream file;
        try
        {
            file = new FileStream(native, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                Options = FileOptions.SequentialScan | FileOptions.Asynchronous,
                BufferSize = 0,
            });
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.NotFound, "File not found.", cancellationToken: token).ConfigureAwait(false);
            return;
        }
        catch (UnauthorizedAccessException)
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.AccessDenied, "Windows denied read access.", cancellationToken: token).ConfigureAwait(false);
            return;
        }
        catch (IOException ex)
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.AccessDenied, ex.Message, cancellationToken: token).ConfigureAwait(false);
            return;
        }

        await using (file.ConfigureAwait(false))
        {
            var size = file.Length;
            var start = body.Range?.Start ?? 0;
            var endInclusive = body.Range?.End ?? (size - 1);
            if (start < 0 || (size > 0 && start >= size) || (size == 0 && start != 0) || endInclusive < start - 1)
            {
                throw new InvalidRequestException("Range not satisfiable.");
            }

            endInclusive = Math.Min(endInclusive, size - 1);
            var length = Math.Max(0, endInclusive - start + 1);
            var startInfo = new FileInfo(native);
            var mtime = startInfo.LastWriteTimeUtc.Ticks;
            file.Seek(start, SeekOrigin.Begin);

            await sender.SendAsync(
                MessageType.StreamStart,
                new StreamStartBody
                {
                    Size = size,
                    Sha256 = item.Size == size && item.Modified.UtcTicks == mtime && body.Range is null ? item.Sha256 : null,
                    Modified = new DateTimeOffset(mtime, TimeSpan.Zero),
                },
                ProtocolJsonContext.Default.StreamStartBody,
                request.Id,
                cancellationToken: token).ConfigureAwait(false);

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var frame = ArrayPool<byte>.Shared.Rent(ProtocolLimits.BinaryHeaderSize + ProtocolLimits.MaxChunkPayload);
            long sent = 0;
            uint seq = 0;
            var truncated = false;
            try
            {
                while (sent < length)
                {
                    var want = (int)Math.Min(ProtocolLimits.MaxChunkPayload, length - sent);
                    var allowed = await stream.Credit.TakeAsync(want, token).ConfigureAwait(false);
                    var payload = frame.AsMemory(ProtocolLimits.BinaryHeaderSize, allowed);
                    var read = await ReadFullyAsync(file, payload, token).ConfigureAwait(false);
                    if (read < allowed)
                    {
                        truncated = true;
                        break;
                    }

                    sha.AppendData(payload.Span);
                    await Limiter.WaitAsync(read, token).ConfigureAwait(false);
                    var n = BinaryFrame.Write(frame, streamId, seq++, payload.Span);
                    await sender.SendBinaryAsync(frame.AsMemory(0, n), token).ConfigureAwait(false);
                    sent += read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(frame);
            }

            var endInfo = new FileInfo(native);
            if (truncated || !endInfo.Exists || endInfo.Length != size || endInfo.LastWriteTimeUtc.Ticks != mtime)
            {
                await sender.SendErrorAsync(request.Id, ErrorCode.Changed, "File changed while it was read.", cancellationToken: token).ConfigureAwait(false);
                return;
            }

            await sender.SendAsync(
                MessageType.StreamEnd,
                new StreamEndBody { Bytes = sent, Sha256 = Convert.ToHexStringLower(sha.GetHashAndReset()) },
                ProtocolJsonContext.Default.StreamEndBody,
                request.Id,
                cancellationToken: token).ConfigureAwait(false);
        }
    }

    private static async Task<int> ReadFullyAsync(FileStream file, Memory<byte> buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await file.ReadAsync(buffer[total..], ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }

    /// <summary>Resolves share + path or answers with the matching error and returns null.</summary>
    private async Task<(IndexedShare Share, string Native)?> ResolveAsync(Envelope request, string? shareId, string? path, IProtocolSender sender, CancellationToken ct, bool mayBeGone = false)
    {
        var share = RequireShare(shareId);
        if (share is null)
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.ShareUnknown, "Share is unknown or not enabled.", cancellationToken: ct).ConfigureAwait(false);
            return null;
        }

        if (!Directory.Exists(share.FullRoot))
        {
            // E.g. an unplugged drive: its files are not gone, so "not found" would be wrong.
            await sender.SendErrorAsync(request.Id, ErrorCode.Busy, "The shared folder is not available.", 60, ct).ConfigureAwait(false);
            return null;
        }

        var rejection = SharePath.TryResolve(share.FullRoot, path, out var native);
        if (rejection is PathRejection.Empty or PathRejection.NotRooted)
        {
            throw new InvalidRequestException("Invalid path.");
        }

        // Only for a file that has to exist: its folder may have been deleted, too.
        if (rejection != PathRejection.None
            || (!mayBeGone && !FileFilter.AncestorsAllowed(share.FullRoot, native, share.CaseInsensitive, _options)))
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.OutsideShare, "Path is outside the share.", cancellationToken: ct).ConfigureAwait(false);
            return null;
        }

        return (share, native);
    }

    private IndexedShare? RequireShare(string? shareId) =>
        string.IsNullOrEmpty(shareId) ? throw new InvalidRequestException("share_id is required.") : _shares.GetServableShare(shareId);

    /// <summary>Current metadata of a servable file; hashes from the index when still valid.</summary>
    private Item? DescribeFile(IndexedShare share, string native)
    {
        var info = new FileInfo(native);
        if (!info.Exists || !FileFilter.IncludeFile(info.Name, info.Attributes, _options))
        {
            return null;
        }

        var protocol = SharePath.ToProtocol(share.FullRoot, info.FullName);
        var indexed = _index.GetFile(share.ShareId, SharePath.Key(protocol, share.CaseInsensitive));
        var sameVersion = indexed is not null && indexed.Size == info.Length && indexed.ModifiedTicks == info.LastWriteTimeUtc.Ticks;
        return new Item
        {
            FileId = _identity.GetFileId(info.FullName),
            Path = protocol,
            Size = info.Length,
            Modified = new DateTimeOffset(info.LastWriteTimeUtc.Ticks, TimeSpan.Zero),
            Created = new DateTimeOffset(info.CreationTimeUtc.Ticks, TimeSpan.Zero),
            Sha256 = sameVersion ? indexed!.Sha256 : null,
            QuickXorHash = sameVersion ? indexed!.QuickXorHash : null,
            Attributes = (info.Attributes & FileAttributes.ReadOnly) != 0 ? ["readonly"] : [],
        };
    }

    private static T Parse<T>(Envelope request, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            if (request.Body.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidRequestException("Body must be an object.");
            }

            return request.Body.Deserialize(typeInfo) ?? throw new InvalidRequestException("Empty body.");
        }
        catch (JsonException ex)
        {
            throw new InvalidRequestException("Malformed body: " + ex.Message);
        }
    }

    private sealed class ActiveStream : IDisposable
    {
        private readonly CancellationTokenSource _cts;

        public ActiveStream(CancellationToken connection)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(connection);
        }

        public CreditGate Credit { get; } = new(ProtocolLimits.InitialCredit);

        public CancellationToken Token => _cts.Token;

        public void Cancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose() => _cts.Dispose();
    }

    private sealed class InvalidRequestException(string message) : Exception(message);
}
