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
