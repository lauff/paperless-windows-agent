using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PaperlessAgent.Core.Hashing;
using PaperlessAgent.Core.Indexing;
using PaperlessAgent.Core.Paths;
using PaperlessAgent.Core.Platform;
using PaperlessAgent.Core.Protocol;

namespace PaperlessAgent.Core.Handlers;

/// <summary>Whether a share accepts uploads.</summary>
public enum UploadAccess
{
    /// <summary>Unknown share, or not enabled by the server.</summary>
    UnknownShare,

    /// <summary>The user did not allow uploads into this share.</summary>
    NotAllowed,

    Allowed,
}

/// <summary>Where uploads may go: shares the server enabled and the user allowed uploads for.</summary>
public interface IUploadShares
{
    /// <summary>Access and, when allowed, the share root.</summary>
    (UploadAccess Access, string? Root) GetUploadShare(string shareId);
}

/// <summary>Free space of the volume that holds a folder (abstracted for tests).</summary>
public interface IDiskSpace
{
    /// <summary>Available bytes for the current user, or null if unknown.</summary>
    long? GetAvailableBytes(string folder);
}

/// <summary>Production implementation via <see cref="DriveInfo"/>.</summary>
public sealed class DriveDiskSpace : IDiskSpace
{
    public long? GetAvailableBytes(string folder)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folder));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>Limits and timings of the upload handler.</summary>
public sealed record UploadOptions
{
    /// <summary>Free space that must remain on the volume after the upload.</summary>
    public long ReserveBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>An upload without data for this long is aborted.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(2);

    public int MaxParallelUploads { get; init; } = 2;

    /// <summary>Temp files of crashed uploads older than this are removed from the folder of a new upload.</summary>
    public TimeSpan StaleTempAge { get; init; } = TimeSpan.FromHours(24);

    /// <summary>How many <c>name (n).ext</c> variants are tried before giving up.</summary>
    public int MaxNameAttempts { get; init; } = 1000;
}

/// <summary>
/// Handles <c>upload</c>, the only write in the protocol, into a share where the user allowed
/// uploads. The data is written to a hidden temp file <c>.paperless-upload-&lt;id&gt;.tmp</c>
/// created with <see cref="FileMode.CreateNew"/> in the target folder, verified (size and SHA-256) and then renamed to the final name without ever
/// replacing an existing file (<c>name (1).pdf</c>, <c>name (2).pdf</c> … on conflict). Existing
/// files are never opened for writing. On any failure the temp file (and folders this upload
/// created, if still empty) are removed.
/// </summary>
public sealed class UploadHandler
{
    private readonly IUploadShares _target;
    private readonly IFileIdentityProvider _identity;
    private readonly IDiskSpace _disk;
    private readonly UploadOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly BandwidthLimiter _limiter;
    private readonly ConcurrentDictionary<Guid, UploadStream> _streams = new();

    public UploadHandler(
        IUploadShares target,
        IFileIdentityProvider identity,
        IDiskSpace? disk = null,
        UploadOptions? options = null,
        ILogger? logger = null,
        TimeProvider? time = null,
        BandwidthLimiter? limiter = null)
    {
        _limiter = limiter ?? BandwidthLimiter.Unlimited;
        _target = target;
        _identity = identity;
        _disk = disk ?? new DriveDiskSpace();
        _options = options ?? new UploadOptions();
        _logger = logger ?? NullLogger.Instance;
        _time = time ?? TimeProvider.System;
    }

    public int ActiveUploads => _streams.Count;

    public async Task HandleAsync(Envelope request, UploadRequest body, IProtocolSender sender, CancellationToken cancellationToken)
    {
        var validation = Validate(body);
        if (validation is not null)
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.InvalidRequest, validation, cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        var (access, root) = _target.GetUploadShare(body.ShareId!);
        if (access == UploadAccess.UnknownShare)
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.ShareUnknown, "Share is unknown or not enabled.", cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        if (access != UploadAccess.Allowed || root is null)
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.UploadNotAllowed, "Uploads are not allowed for this share.", cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!Directory.Exists(target))
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.UploadNotAllowed, "The shared folder is not available.", cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        var folder = ResolveFolder(target, body.Folder, out var invalidFolder);
        if (invalidFolder)
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.InvalidRequest, "Invalid folder.", cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        if (folder is null || SharePath.TryResolve(folder, "/" + body.Name, out _) != PathRejection.None)
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.OutsideShare, "Folder or name resolves outside the share.", cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        var free = _disk.GetAvailableBytes(target);
        if (free is { } available && available - body.Size < _options.ReserveBytes)
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.NoSpace, "Not enough free space for the upload.", 3600, cancellationToken).ConfigureAwait(false);
            return;
        }

        var streamId = Guid.NewGuid();
        using var stream = new UploadStream(request.Id, streamId, body.Size, cancellationToken);
        if (!TryRegister(stream))
        {
            await sender.SendErrorAsync(request.Id, ErrorCode.Busy, "Too many parallel uploads.", 5, cancellationToken).ConfigureAwait(false);
            return;
        }

        var created = new List<string>();
        string? temp = null;
        FileStream? file = null;
        Outcome? failure = null;
        var committed = false;
        try
        {
            CreateFolders(target, folder, created);
            RemoveStaleTempFiles(folder);
            temp = Path.Combine(folder, $"{FileFilter.UploadTempPrefix}{streamId:N}.tmp");
            file = OpenTemp(temp);

            await sender.SendAsync(
                MessageType.UploadReady,
                new UploadReadyBody { StreamId = streamId.ToString() },
                ProtocolJsonContext.Default.UploadReadyBody,
                request.Id,
                cancellationToken: stream.Token).ConfigureAwait(false);

            var outcome = await ReceiveAsync(stream, file, body, sender).ConfigureAwait(false);
            if (outcome.ErrorCode is not null)
            {
                throw new UploadFailedException(outcome);
            }

            file.Flush(flushToDisk: true);
            await file.DisposeAsync().ConfigureAwait(false);
            file = null;
            ClearTempAttributes(temp);

            var final = CommitWithoutOverwrite(temp, folder, body.Name!);
            if (final is null)
            {
                throw new UploadFailedException(new Outcome(ErrorCode.AccessDenied, "No free file name found in the upload folder."));
            }

            committed = true;
            temp = null;
            created.Clear();
            var protocol = SharePath.ToProtocol(target, final);
            Log.UploadCreated(_logger, protocol, body.Size);
            await sender.SendAsync(
                MessageType.UploadResult,
                new UploadResultBody { Path = protocol, Item = Describe(final, protocol, outcome) },
                ProtocolJsonContext.Default.UploadResultBody,
                request.Id,
                cancellationToken: stream.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stream.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // stream_cancel from the server: no final message.
        }
        catch (UploadFailedException ex)
        {
            failure = ex.Outcome;
        }
        catch (UnauthorizedAccessException) when (!committed)
        {
            failure = new Outcome(ErrorCode.AccessDenied, "Windows denied write access to the upload folder.");
        }
        catch (IOException ex) when (!committed && IsDiskFull(ex))
        {
            failure = new Outcome(ErrorCode.NoSpace, "The disk is full.");
        }
        catch (IOException ex) when (!committed)
        {
            failure = new Outcome(ErrorCode.AccessDenied, ex.Message);
        }
        finally
        {
            // Unregister first so late frames are dropped, then remove everything this upload
            // created, and only then answer: the server never sees an error while files remain.
            _streams.TryRemove(streamId, out _);
            if (file is not null)
            {
                await file.DisposeAsync().ConfigureAwait(false);
            }

            Cleanup(temp, created);
        }

        if (failure is not null)
        {
            await TrySendErrorAsync(sender, request.Id, failure.ErrorCode!, failure.Message ?? string.Empty, failure.ErrorCode == ErrorCode.NoSpace ? 3600 : null, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Routes a binary frame from the receive loop. Returns false if it does not belong to an upload.
    /// Never blocks: flow control bounds the buffered data to the granted credit.
    /// </summary>
    public bool OnBinary(byte[] frame)
    {
        if (!BinaryFrame.TryRead(frame, out var streamId, out _, out _) || !_streams.TryGetValue(streamId, out var stream))
        {
            return false;
        }

        stream.Enqueue(frame);
        return true;
    }

    /// <summary>Routes <c>stream_end</c>. Returns false if it does not belong to an upload.</summary>
    public bool OnStreamEnd(Envelope message)
    {
        StreamEndBody? end;
        try
        {
            end = message.Body.ValueKind == JsonValueKind.Object ? message.Body.Deserialize(ProtocolJsonContext.Default.StreamEndBody) : null;
        }
        catch (JsonException)
        {
            end = null;
        }

        foreach (var stream in _streams.Values)
        {
            if ((end?.StreamId is { } id && Guid.TryParse(id, out var guid) && guid == stream.StreamId)
                || (message.ReplyTo is not null && message.ReplyTo == stream.RequestId))
            {
                stream.End(end ?? new StreamEndBody { Bytes = -1 });
                return true;
            }
        }

        return false;
    }

    /// <summary>Routes <c>stream_cancel</c>. Returns false if it does not belong to an upload.</summary>
    public bool OnCancel(StreamCancelBody cancel)
    {
        if (Guid.TryParse(cancel.StreamId, out var id) && _streams.TryGetValue(id, out var stream))
        {
            stream.Cancel();
            return true;
        }

        return false;
    }

    /// <summary>Cancels all uploads (connection lost); their temp files are removed.</summary>
    public void CancelAll()
    {
        foreach (var stream in _streams.Values)
        {
            stream.Cancel();
        }
    }

    private bool TryRegister(UploadStream stream)
    {
        lock (_streams)
        {
            return _streams.Count < _options.MaxParallelUploads && _streams.TryAdd(stream.StreamId, stream);
        }
    }

    private async Task<Outcome> ReceiveAsync(UploadStream stream, FileStream file, UploadRequest body, IProtocolSender sender)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var quickXor = new QuickXorHash();
        long received = 0;
        uint expectedSeq = 0;
        while (true)
        {
            var next = await stream.ReadAsync(_options.IdleTimeout, _time).ConfigureAwait(false);
            switch (next)
            {
                case null:
                    return new Outcome(ErrorCode.InvalidRequest, $"No upload data for {_options.IdleTimeout.TotalSeconds:0} s.");
                case UploadStream.Violation violation:
                    return new Outcome(ErrorCode.InvalidRequest, violation.Message);
                case UploadStream.Chunk chunk:
                    BinaryFrame.TryRead(chunk.Frame, out _, out var seq, out _);
                    var payload = chunk.Frame.AsMemory(ProtocolLimits.BinaryHeaderSize);
                    if (seq != expectedSeq)
                    {
                        return new Outcome(ErrorCode.InvalidRequest, $"Expected chunk {expectedSeq}, got {seq}.");
                    }

                    if (received + payload.Length > body.Size)
                    {
                        return new Outcome(ErrorCode.InvalidRequest, "More data than announced.");
                    }

                    expectedSeq++;
                    await file.WriteAsync(payload, stream.Token).ConfigureAwait(false);
                    sha.AppendData(payload.Span);
                    quickXor.Append(payload.Span);
                    received += payload.Length;
                    if (payload.Length > 0)
                    {
                        // Throttling happens by granting credit later, so the server slows down.
                        await _limiter.WaitAsync(payload.Length, stream.Token).ConfigureAwait(false);
                        stream.Grant(payload.Length);
                        await sender.SendAsync(
                            MessageType.StreamCredit,
                            new StreamCreditBody { StreamId = stream.StreamId.ToString(), Bytes = payload.Length },
                            ProtocolJsonContext.Default.StreamCreditBody,
                            cancellationToken: stream.Token).ConfigureAwait(false);
                    }

                    break;
                case UploadStream.Ended ended:
                    var actual = Convert.ToHexStringLower(sha.GetHashAndReset());
                    if (received != body.Size || ended.Body.Bytes != received)
                    {
                        return new Outcome(ErrorCode.HashMismatch, $"Received {received} bytes, announced {body.Size}, stream_end said {ended.Body.Bytes}.");
                    }

                    if (!string.Equals(actual, body.Sha256, StringComparison.OrdinalIgnoreCase)
                        || (ended.Body.Sha256 is { } endSha && !string.Equals(actual, endSha, StringComparison.OrdinalIgnoreCase)))
                    {
                        return new Outcome(ErrorCode.HashMismatch, "SHA-256 of the received data does not match.");
                    }

                    return new Outcome(null, null, actual, quickXor.GetHashBase64());
            }
        }
    }

    private static string? Validate(UploadRequest body)
    {
        if (string.IsNullOrEmpty(body.ShareId))
        {
            return "share_id is required.";
        }

        if (string.IsNullOrEmpty(body.Name) || body.Name.Contains('/', StringComparison.Ordinal) || body.Name.Contains('\\', StringComparison.Ordinal))
        {
            return "name must be a single file name.";
        }

        if (body.Name.StartsWith(FileFilter.UploadTempPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return "name uses a reserved prefix.";
        }

        if (body.Size < 0)
        {
            return "size must not be negative.";
        }

        if (body.Sha256 is not { Length: 64 } sha || !sha.All(char.IsAsciiHexDigit))
        {
            return "sha256 must be 64 hex characters.";
        }

        return null;
    }

    /// <summary>
    /// Resolves the folder below the target. Returns null if it leaves the target (traversal,
    /// ADS, device names, or an existing reparse point on the way).
    /// </summary>
    private static string? ResolveFolder(string target, string? folder, out bool invalid)
    {
        invalid = false;
        if (string.IsNullOrEmpty(folder) || SharePath.Normalize(folder) == "/")
        {
            return target;
        }

        var rejection = SharePath.TryResolve(target, folder, out var native);
        if (rejection is PathRejection.NotRooted or PathRejection.Empty)
        {
            invalid = true;
            return null;
        }

        if (rejection != PathRejection.None)
        {
            return null;
        }

        for (var current = native; current.Length > target.Length; current = Path.GetDirectoryName(current)!)
        {
            if (File.Exists(current))
            {
                return null; // a file where a folder is expected
            }

            if (Directory.Exists(current) && (new DirectoryInfo(current).Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }
        }

        return native;
    }

    /// <summary>Creates missing folders below the target and records them for cleanup.</summary>
    private static void CreateFolders(string target, string folder, List<string> created)
    {
        var missing = new Stack<string>();
        for (var current = folder; current.Length > target.Length && !Directory.Exists(current); current = Path.GetDirectoryName(current)!)
        {
            missing.Push(current);
        }

        while (missing.Count > 0)
        {
            var dir = missing.Pop();
            Directory.CreateDirectory(dir);
            created.Add(dir);
        }
    }

    private static FileStream OpenTemp(string path)
    {
        var file = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        });
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(path, FileAttributes.Hidden | FileAttributes.NotContentIndexed);
        }

        return file;
    }

    private static void ClearTempAttributes(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    /// <summary>
    /// Renames the temp file to <paramref name="name"/> or the first free <c>name (n).ext</c>.
    /// The rename never replaces an existing file (MoveFileEx without REPLACE_EXISTING on Windows,
    /// link/unlink on Unix), so a file that appears concurrently is never overwritten either.
    /// </summary>
    private string? CommitWithoutOverwrite(string temp, string folder, string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var attempt = 0; attempt < _options.MaxNameAttempts; attempt++)
        {
            var candidate = Path.Combine(folder, attempt == 0 ? name : string.Create(CultureInfo.InvariantCulture, $"{stem} ({attempt}){extension}"));
            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                continue;
            }

            try
            {
                File.Move(temp, candidate, overwrite: false);
                return candidate;
            }
            catch (IOException) when (File.Exists(candidate) || Directory.Exists(candidate))
            {
                // Created concurrently: try the next name.
            }
        }

        return null;
    }

    private void RemoveStaleTempFiles(string folder)
    {
        try
        {
            var cutoff = _time.GetUtcNow().UtcDateTime - _options.StaleTempAge;
            foreach (var path in Directory.EnumerateFiles(folder, FileFilter.UploadTempPrefix + "*.tmp"))
            {
                if (File.GetLastWriteTimeUtc(path) < cutoff)
                {
                    File.Delete(path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.UploadCleanupFailed(_logger, folder, ex.Message);
        }
    }

    private void Cleanup(string? temp, List<string> created)
    {
        try
        {
            if (temp is not null && File.Exists(temp))
            {
                File.Delete(temp);
            }

            for (var i = created.Count - 1; i >= 0; i--)
            {
                if (Directory.Exists(created[i]) && !Directory.EnumerateFileSystemEntries(created[i]).Any())
                {
                    Directory.Delete(created[i]);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.UploadCleanupFailed(_logger, temp ?? string.Empty, ex.Message);
        }
    }

    private Item Describe(string path, string protocol, Outcome outcome)
    {
        var info = new FileInfo(path);
        return new Item
        {
            FileId = _identity.GetFileId(path),
            Path = protocol,
            Size = info.Length,
            Modified = new DateTimeOffset(info.LastWriteTimeUtc.Ticks, TimeSpan.Zero),
            Created = new DateTimeOffset(info.CreationTimeUtc.Ticks, TimeSpan.Zero),
            Sha256 = outcome.Sha256,
            QuickXorHash = outcome.QuickXorHash,
            Attributes = [],
        };
    }

    private static bool IsDiskFull(IOException ex)
    {
        const int ErrorHandleDiskFull = 0x27;
        const int ErrorDiskFull = 0x70;
        const int Enospc = 28;
        var code = ex.HResult & 0xFFFF;
        return code is ErrorHandleDiskFull or ErrorDiskFull || (!OperatingSystem.IsWindows() && code == Enospc);
    }

    private static async Task TrySendErrorAsync(IProtocolSender sender, string replyTo, string code, string message, int? retryAfter, CancellationToken ct)
    {
        try
        {
            await sender.SendErrorAsync(replyTo, code, message, retryAfter, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or System.Net.WebSockets.WebSocketException)
        {
        }
    }

    private sealed class UploadFailedException(Outcome outcome) : Exception(outcome.Message)
    {
        public Outcome Outcome { get; } = outcome;
    }

    private sealed record Outcome(string? ErrorCode, string? Message, string? Sha256 = null, string? QuickXorHash = null);

    /// <summary>State of one upload stream; fed by the receive loop, drained by the upload task.</summary>
    private sealed class UploadStream : IDisposable
    {
        private readonly Channel<object> _inbox = Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = true });
        private readonly CancellationTokenSource _cts;
        private long _granted = ProtocolLimits.InitialCredit;
        private long _queued;

        public UploadStream(string requestId, Guid streamId, long size, CancellationToken connection)
        {
            RequestId = requestId;
            StreamId = streamId;
            Size = size;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(connection);
        }

        public string RequestId { get; }

        public Guid StreamId { get; }

        public long Size { get; }

        public CancellationToken Token => _cts.Token;

        public void Enqueue(byte[] frame)
        {
            var total = Interlocked.Add(ref _queued, frame.Length - ProtocolLimits.BinaryHeaderSize);
            if (total > Interlocked.Read(ref _granted))
            {
                _inbox.Writer.TryWrite(new Violation("Server sent more data than credit was granted."));
                return;
            }

            _inbox.Writer.TryWrite(new Chunk(frame));
        }

        public void Grant(long bytes) => Interlocked.Add(ref _granted, bytes);

        public void End(StreamEndBody body) => _inbox.Writer.TryWrite(new Ended(body));

        /// <summary>Next item, or null after <paramref name="idle"/> without data.</summary>
        public async Task<object?> ReadAsync(TimeSpan idle, TimeProvider time)
        {
            using var timeout = new CancellationTokenSource(idle, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, _cts.Token);
            try
            {
                return await _inbox.Reader.ReadAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !_cts.IsCancellationRequested)
            {
                return null;
            }
        }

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

        public sealed record Chunk(byte[] Frame);

        public sealed record Ended(StreamEndBody Body);

        public sealed record Violation(string Message);
    }
}
