using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using PaperlessAgent.Core.Connection;
using PaperlessAgent.Core.Protocol;

namespace PaperlessAgent.MockServer;

/// <summary>Result of a download driven by the mock server.</summary>
public sealed record DownloadResult(
    StreamStartBody? Start,
    byte[] Data,
    StreamEndBody? End,
    ErrorBody? Error,
    IReadOnlyList<uint> Sequences,
    long MaxInFlight);

/// <summary>Result of an upload driven by the mock server.</summary>
public sealed record UploadOutcome(
    UploadReadyBody? Ready,
    UploadResultBody? Result,
    ErrorBody? Error,
    long CreditGranted,
    long BytesSent);

/// <summary>How the mock server misbehaves during an upload (all off = a correct server).</summary>
public sealed record UploadBehavior
{
    public int ChunkSize { get; init; } = 64 * 1024;

    /// <summary>Send this SHA-256 in the request instead of the real one.</summary>
    public string? AnnouncedSha256 { get; init; }

    /// <summary>Announce this size instead of the real one.</summary>
    public long? AnnouncedSize { get; init; }

    /// <summary>Ignore credit and send everything at once.</summary>
    public bool IgnoreCredit { get; init; }

    /// <summary>Send <c>stream_cancel</c> after this many bytes and stop.</summary>
    public long? CancelAfterBytes { get; init; }

    /// <summary>Stop sending after this many bytes without stream_end (idle timeout test).</summary>
    public long? StallAfterBytes { get; init; }

    /// <summary>Drop the connection after this many bytes.</summary>
    public long? AbortAfterBytes { get; init; }

    /// <summary>Identify the stream in stream_end by <c>stream_id</c> instead of <c>reply_to</c>.</summary>
    public bool EndByStreamId { get; init; }

    /// <summary><c>fail</c>: ask the agent not to pick another name.</summary>
    public string? Conflict { get; init; }

    /// <summary>Skip this chunk sequence number.</summary>
    public uint? SkipSequence { get; init; }

    /// <summary>Called after upload_ready, before the first chunk.</summary>
    public Func<Task>? AfterReady { get; init; }
}

/// <summary>Server side of one agent connection.</summary>
public sealed class MockAgentConnection
{
    private readonly WebSocketChannel _channel;
    private readonly MockServerOptions _options;
    private readonly ConcurrentDictionary<string, Channel<Frame>> _pending = new(StringComparer.Ordinal);
    private readonly Channel<Envelope> _unsolicited = Channel.CreateUnbounded<Envelope>();
    private readonly CancellationTokenSource _closed = new();

    internal MockAgentConnection(WebSocket socket, MockServerOptions options)
    {
        _channel = new WebSocketChannel(socket);
        _options = options;
    }

    public HelloBody? Hello { get; private set; }

    /// <summary>The <c>hello</c> envelope exactly as the agent sent it (conformance fixtures).</summary>
    public Envelope? HelloMessage { get; private set; }

    /// <summary>All unsolicited messages (heartbeat, changes_available, shares_changed …) in order.</summary>
    public ConcurrentQueue<Envelope> Log { get; } = new();

    public bool IsClosed => _closed.IsCancellationRequested;

    public CancellationToken Closed => _closed.Token;

    internal async Task RunAsync(Action onWelcomed, CancellationToken aborted)
    {
        try
        {
            var first = await _channel.ReceiveAsync(aborted).ConfigureAwait(false);
            if (first?.Message is not { Type: MessageType.Hello } hello)
            {
                await _channel.CloseAsync((WebSocketCloseStatus)CloseCode.ProtocolError, "expected hello", CancellationToken.None).ConfigureAwait(false);
                return;
            }

            HelloMessage = hello;
            Hello = hello.Body.Deserialize(ProtocolJsonContext.Default.HelloBody);
            if (_options.CloseOnHello is { } code)
            {
                await _channel.CloseAsync((WebSocketCloseStatus)code, "closed by mock", CancellationToken.None).ConfigureAwait(false);
                await DrainAsync(aborted).ConfigureAwait(false);
                return;
            }

            if (_options.IgnoreHello)
            {
                await DrainAsync(aborted).ConfigureAwait(false);
                return;
            }

            await _channel.SendAsync(
                MessageType.Welcome,
                new WelcomeBody
                {
                    Protocol = _options.WelcomeProtocol,
                    ServerVersion = _options.ServerVersion,
                    HeartbeatInterval = _options.HeartbeatInterval,
                    Shares = StatesFor(Hello?.Shares ?? []),
                    Hints = new Dictionary<string, ShareHints>(_options.Hints),
                },
                ProtocolJsonContext.Default.WelcomeBody,
                hello.Id,
                cancellationToken: aborted).ConfigureAwait(false);
            onWelcomed();

            while (!aborted.IsCancellationRequested)
            {
                var frame = await _channel.ReceiveAsync(aborted).ConfigureAwait(false);
                if (frame is null)
                {
                    await _channel.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false);
                    return;
                }

                await RouteAsync(frame, aborted).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ProtocolViolationException)
        {
        }
        finally
        {
            await _closed.CancelAsync().ConfigureAwait(false);
            foreach (var pending in _pending.Values)
            {
                pending.Writer.TryComplete();
            }

            _unsolicited.Writer.TryComplete();
        }
    }

    private async Task DrainAsync(CancellationToken aborted)
    {
        while (await _channel.ReceiveAsync(aborted).ConfigureAwait(false) is not null)
        {
        }
    }

    private IReadOnlyList<ShareState> StatesFor(IEnumerable<Share> shares) =>
        shares.Select(s => new ShareState
        {
            ShareId = s.ShareId,
            State = _options.ShareStates.TryGetValue(s.ShareId, out var st) ? st : _options.DefaultShareState,
            Mode = _options.ShareModes.TryGetValue(s.ShareId, out var mode) ? mode : null,
            DriveId = Math.Abs(s.ShareId.GetHashCode(StringComparison.Ordinal) % 1000),
        }).ToList();

    private async Task RouteAsync(Frame frame, CancellationToken ct)
    {
        if (frame.Binary is not null)
        {
            if (BinaryFrame.TryRead(frame.Binary, out var streamId, out _, out _)
                && _pending.TryGetValue(streamId.ToString(), out var stream))
            {
                await stream.Writer.WriteAsync(frame, ct).ConfigureAwait(false);
            }

            return;
        }

        var message = frame.Message!;
        if (message.Type == MessageType.StreamCredit
            && message.Body.ValueKind == JsonValueKind.Object
            && message.Body.TryGetProperty("stream_id", out var sid)
            && sid.GetString() is { } creditStream
            && _pending.TryGetValue(creditStream, out var creditInbox))
        {
            await creditInbox.Writer.WriteAsync(frame, ct).ConfigureAwait(false);
            return;
        }

        if (message.ReplyTo is not null && _pending.TryGetValue(message.ReplyTo, out var waiter))
        {
            await waiter.Writer.WriteAsync(frame, ct).ConfigureAwait(false);
            return;
        }

        switch (message.Type)
        {
            case MessageType.Heartbeat:
                await _channel.SendAsync(MessageType.HeartbeatAck, new EmptyBody(), ProtocolJsonContext.Default.EmptyBody, message.Id, cancellationToken: ct).ConfigureAwait(false);
                break;
            case MessageType.SharesChanged:
                var shares = message.Body.Deserialize(ProtocolJsonContext.Default.SharesChangedBody)?.Shares ?? [];
                await _channel.SendAsync(
                    MessageType.SharesState,
                    new WelcomeBody { Shares = StatesFor(shares), Hints = new Dictionary<string, ShareHints>(_options.Hints) },
                    ProtocolJsonContext.Default.WelcomeBody,
                    message.Id,
                    cancellationToken: ct).ConfigureAwait(false);
                break;
        }

        Log.Enqueue(message);
        await _unsolicited.Writer.WriteAsync(message, ct).ConfigureAwait(false);
    }

    /// <summary>Sends a request and returns its final answer (result or error).</summary>
    public async Task<Envelope> RequestAsync<T>(string type, T body, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, TimeSpan? timeout = null)
    {
        var id = Envelope.NewId();
        var inbox = Channel.CreateUnbounded<Frame>();
        _pending[id] = inbox;
        try
        {
            await _channel.SendAsync(type, body, typeInfo, id: id).ConfigureAwait(false);
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(30));
            var frame = await inbox.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
            return frame.Message!;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Sends a raw JSON body (for malformed-request tests).</summary>
    public async Task<Envelope> RequestRawAsync(string type, string jsonBody, TimeSpan? timeout = null)
    {
        var id = Envelope.NewId();
        var inbox = Channel.CreateUnbounded<Frame>();
        _pending[id] = inbox;
        try
        {
            using var doc = JsonDocument.Parse(jsonBody);
            await _channel.SendEnvelopeAsync(new Envelope { Type = type, Id = id, Body = doc.RootElement.Clone() }).ConfigureAwait(false);
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(30));
            return (await inbox.Reader.ReadAsync(cts.Token).ConfigureAwait(false)).Message!;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public Task<Envelope> ListAsync(string shareId, string? pageToken = null, int pageSize = 1000) =>
        RequestAsync(MessageType.List, new ListRequest { ShareId = shareId, PageToken = pageToken, PageSize = pageSize }, ProtocolJsonContext.Default.ListRequest);

    public Task<Envelope> ChangesAsync(string shareId, string? cursor, int limit = 1000) =>
        RequestAsync(MessageType.Changes, new ChangesRequest { ShareId = shareId, Cursor = cursor, Limit = limit }, ProtocolJsonContext.Default.ChangesRequest);

    public Task<Envelope> StatAsync(string shareId, string path, string? fileId = null) =>
        RequestAsync(MessageType.Stat, new StatRequest { ShareId = shareId, Path = path, FileId = fileId }, ProtocolJsonContext.Default.StatRequest);

    public Task<Envelope> ListFolderAsync(string shareId, string folder, string? pageToken = null, int? pageSize = null) =>
        RequestAsync(MessageType.ListFolder, new ListFolderRequest { ShareId = shareId, Folder = folder, PageToken = pageToken, PageSize = pageSize }, ProtocolJsonContext.Default.ListFolderRequest);

    /// <summary>Moves the file described by <paramref name="item"/> (from <c>stat</c>).</summary>
    public Task<Envelope> MoveAsync(string shareId, Item item, string folder, string name, string? targetShareId = null) =>
        RequestAsync(
            MessageType.Move,
            new MoveRequest { ShareId = shareId, Path = item.Path, FileId = item.FileId, Size = item.Size, Modified = item.Modified, TargetShareId = targetShareId, Folder = folder, Name = name },
            ProtocolJsonContext.Default.MoveRequest);

    public Task<Envelope> DeleteAsync(string shareId, Item item, string reason) =>
        RequestAsync(
            MessageType.Delete,
            new DeleteRequest { ShareId = shareId, Path = item.Path, FileId = item.FileId, Size = item.Size, Modified = item.Modified, Reason = reason },
            ProtocolJsonContext.Default.DeleteRequest);

    public Task<Envelope> FindDeletedAsync(string shareId, Item item) =>
        RequestAsync(
            MessageType.FindDeleted,
            new FindDeletedRequest { ShareId = shareId, Path = item.Path, FileId = item.FileId, Size = item.Size, Modified = item.Modified },
            ProtocolJsonContext.Default.FindDeletedRequest);

    /// <summary>Restores a file from the recycle bin, or from the trash folder with <see cref="RestoreRequest.TrashPath"/>.</summary>
    public Task<Envelope> RestoreAsync(RestoreRequest request) =>
        RequestAsync(MessageType.Restore, request, ProtocolJsonContext.Default.RestoreRequest);

    public Task<Envelope> PurgeAsync(PurgeRequest request) =>
        RequestAsync(MessageType.Purge, request, ProtocolJsonContext.Default.PurgeRequest);

    /// <summary>
    /// Downloads a file. Grants credit in <paramref name="creditStep"/> increments after each
    /// received chunk (null = never grant more than the initial 1 MiB). Optionally cancels after
    /// <paramref name="cancelAfterBytes"/>.
    /// </summary>
    public async Task<DownloadResult> DownloadAsync(
        string shareId,
        string path,
        string? fileId = null,
        ByteRange? range = null,
        long? creditStep = 256 * 1024,
        long? cancelAfterBytes = null,
        Func<Task>? afterStart = null,
        TimeSpan? timeout = null)
    {
        var id = Guid.NewGuid().ToString();
        var inbox = Channel.CreateUnbounded<Frame>();
        _pending[id] = inbox;
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(60));
        try
        {
            await _channel.SendAsync(
                MessageType.Download,
                new DownloadRequest { ShareId = shareId, Path = path, FileId = fileId, Range = range },
                ProtocolJsonContext.Default.DownloadRequest,
                id: id,
                cancellationToken: cts.Token).ConfigureAwait(false);

            StreamStartBody? start = null;
            using var data = new MemoryStream();
            var sequences = new List<uint>();
            long granted = ProtocolLimits.InitialCredit;
            long maxInFlight = 0;
            while (true)
            {
                var frame = await inbox.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
                if (frame.Binary is not null)
                {
                    BinaryFrame.TryRead(frame.Binary, out _, out var seq, out var payload);
                    sequences.Add(seq);
                    data.Write(payload);
                    maxInFlight = Math.Max(maxInFlight, data.Length - (granted - ProtocolLimits.InitialCredit) - 0);
                    if (data.Length > granted)
                    {
                        throw new InvalidOperationException($"Agent sent {data.Length} bytes with only {granted} granted.");
                    }

                    if (cancelAfterBytes is { } cancelAt && data.Length >= cancelAt)
                    {
                        await _channel.SendAsync(MessageType.StreamCancel, new StreamCancelBody { StreamId = id }, ProtocolJsonContext.Default.StreamCancelBody, cancellationToken: cts.Token).ConfigureAwait(false);
                        // Give the agent time to stop; anything after the cancel is ignored.
                        await Task.Delay(300, cts.Token).ConfigureAwait(false);
                        return new DownloadResult(start, data.ToArray(), null, null, sequences, maxInFlight);
                    }

                    if (creditStep is { } step)
                    {
                        granted += step;
                        await _channel.SendAsync(MessageType.StreamCredit, new StreamCreditBody { StreamId = id, Bytes = step }, ProtocolJsonContext.Default.StreamCreditBody, cancellationToken: cts.Token).ConfigureAwait(false);
                    }

                    continue;
                }

                var message = frame.Message!;
                switch (message.Type)
                {
                    case MessageType.StreamStart:
                        start = message.Body.Deserialize(ProtocolJsonContext.Default.StreamStartBody);
                        if (afterStart is not null)
                        {
                            await afterStart().ConfigureAwait(false);
                        }

                        break;
                    case MessageType.StreamEnd:
                        return new DownloadResult(start, data.ToArray(), message.Body.Deserialize(ProtocolJsonContext.Default.StreamEndBody), null, sequences, maxInFlight);
                    case MessageType.Error:
                        return new DownloadResult(start, data.ToArray(), null, message.Body.Deserialize(ProtocolJsonContext.Default.ErrorBody), sequences, maxInFlight);
                }
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// Uploads <paramref name="data"/> like the server would: <c>upload</c>, wait for
    /// <c>upload_ready</c>, send chunks within the granted credit, <c>stream_end</c>, then wait
    /// for <c>upload_result</c> or <c>error</c>. <paramref name="behavior"/> injects faults.
    /// </summary>
    public async Task<UploadOutcome> UploadAsync(string shareId, string folder, string name, byte[] data, UploadBehavior? behavior = null, TimeSpan? timeout = null)
    {
        behavior ??= new UploadBehavior();
        var id = Guid.NewGuid().ToString();
        var inbox = Channel.CreateUnbounded<Frame>();
        _pending[id] = inbox;
        string? streamKey = null;
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(60));
        UploadReadyBody? ready = null;
        long granted = ProtocolLimits.InitialCredit;
        long sent = 0;
        try
        {
            await _channel.SendAsync(
                MessageType.Upload,
                new UploadRequest
                {
                    ShareId = shareId,
                    Folder = folder,
                    Name = name,
                    Size = behavior.AnnouncedSize ?? data.Length,
                    Sha256 = behavior.AnnouncedSha256 ?? Sha256Hex(data),
                    Conflict = behavior.Conflict,
                },
                ProtocolJsonContext.Default.UploadRequest,
                id: id,
                cancellationToken: cts.Token).ConfigureAwait(false);

            var first = (await inbox.Reader.ReadAsync(cts.Token).ConfigureAwait(false)).Message!;
            if (first.Type == MessageType.Error)
            {
                return new UploadOutcome(null, null, first.Body.Deserialize(ProtocolJsonContext.Default.ErrorBody), 0, 0);
            }

            ready = first.Body.Deserialize(ProtocolJsonContext.Default.UploadReadyBody)!;
            streamKey = ready.StreamId;
            _pending[streamKey] = inbox;
            var streamId = Guid.Parse(ready.StreamId);
            if (behavior.AfterReady is not null)
            {
                await behavior.AfterReady().ConfigureAwait(false);
            }

            var frame = new byte[ProtocolLimits.BinaryHeaderSize + ProtocolLimits.MaxChunkPayload];
            uint seq = 0;
            Envelope? early = null;
            while (sent < data.Length && early is null)
            {
                if (behavior.CancelAfterBytes is { } cancelAt && sent >= cancelAt)
                {
                    await _channel.SendAsync(MessageType.StreamCancel, new StreamCancelBody { StreamId = ready.StreamId }, ProtocolJsonContext.Default.StreamCancelBody, cancellationToken: cts.Token).ConfigureAwait(false);
                    await Task.Delay(300, cts.Token).ConfigureAwait(false);
                    return new UploadOutcome(ready, null, null, granted - ProtocolLimits.InitialCredit, sent);
                }

                if (behavior.StallAfterBytes is { } stallAt && sent >= stallAt)
                {
                    break;
                }

                if (behavior.AbortAfterBytes is { } abortAt && sent >= abortAt)
                {
                    Abort();
                    return new UploadOutcome(ready, null, null, granted - ProtocolLimits.InitialCredit, sent);
                }

                var available = behavior.IgnoreCredit ? long.MaxValue : granted - sent;
                if (available <= 0)
                {
                    var reply = (await inbox.Reader.ReadAsync(cts.Token).ConfigureAwait(false)).Message!;
                    early = Absorb(reply, ref granted);
                    continue;
                }

                var n = (int)Math.Min(Math.Min(behavior.ChunkSize, data.Length - sent), available);
                if (behavior.SkipSequence == seq)
                {
                    seq++;
                }

                var length = BinaryFrame.Write(frame, streamId, seq++, data.AsSpan((int)sent, n));
                await _channel.SendBinaryAsync(frame.AsMemory(0, length), cts.Token).ConfigureAwait(false);
                sent += n;
                while (inbox.Reader.TryRead(out var pending) && early is null)
                {
                    early = Absorb(pending.Message!, ref granted);
                }
            }

            if (early is null && behavior.StallAfterBytes is null)
            {
                await _channel.SendAsync(
                    MessageType.StreamEnd,
                    new StreamEndBody { Bytes = sent, Sha256 = Sha256Hex(data.AsSpan(0, (int)sent).ToArray()), StreamId = behavior.EndByStreamId ? ready.StreamId : null },
                    ProtocolJsonContext.Default.StreamEndBody,
                    behavior.EndByStreamId ? null : id,
                    cancellationToken: cts.Token).ConfigureAwait(false);
            }

            while (early is null)
            {
                early = Absorb((await inbox.Reader.ReadAsync(cts.Token).ConfigureAwait(false)).Message!, ref granted);
            }

            return early.Type == MessageType.UploadResult
                ? new UploadOutcome(ready, early.Body.Deserialize(ProtocolJsonContext.Default.UploadResultBody), null, granted - ProtocolLimits.InitialCredit, sent)
                : new UploadOutcome(ready, null, early.Body.Deserialize(ProtocolJsonContext.Default.ErrorBody), granted - ProtocolLimits.InitialCredit, sent);
        }
        finally
        {
            _pending.TryRemove(id, out _);
            if (streamKey is not null)
            {
                _pending.TryRemove(streamKey, out _);
            }
        }
    }

    /// <summary>Applies a stream_credit (returns null) or returns a final message.</summary>
    private static Envelope? Absorb(Envelope message, ref long granted)
    {
        if (message.Type == MessageType.StreamCredit)
        {
            granted += message.Body.Deserialize(ProtocolJsonContext.Default.StreamCreditBody)!.Bytes;
            return null;
        }

        return message;
    }

    /// <summary>Waits for an unsolicited message of a type (heartbeat, changes_available …).</summary>
    public async Task<Envelope> WaitForAsync(string type, Func<Envelope, bool>? predicate = null, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(20));
        while (true)
        {
            var message = await _unsolicited.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
            if (message.Type == type && (predicate is null || predicate(message)))
            {
                return message;
            }
        }
    }

    /// <summary>Sends a server-initiated message without waiting (configure, revoked …).</summary>
    public Task SendAsync<T>(string type, T body, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, string? id = null) =>
        _channel.SendAsync(type, body, typeInfo, id: id);

    /// <summary>Sends and waits for the reply to that message id.</summary>
    public async Task<Envelope> SendAndWaitReplyAsync<T>(string type, T body, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, TimeSpan? timeout = null) =>
        await RequestAsync(type, body, typeInfo, timeout).ConfigureAwait(false);

    public Task CloseAsync(int code, string description) =>
        _channel.CloseAsync((WebSocketCloseStatus)code, description);

    /// <summary>Drops the TCP connection without a close handshake (network loss).</summary>
    public void Abort() => _channel.Socket.Abort();

    public static string Sha256Hex(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
}
