using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PaperlessAgent.Core.Handlers;
using PaperlessAgent.Core.Protocol;

namespace PaperlessAgent.Core.Connection;

/// <summary>Callbacks from a session into the rest of the agent.</summary>
public interface ISessionHost
{
    HelloBody CreateHello();

    HeartbeatBody CreateHeartbeat();

    /// <summary><c>welcome</c>, <c>shares_state</c> or <c>configure</c> arrived.</summary>
    void OnServerState(WelcomeBody state);

    /// <summary>
    /// Stores a rotated token durably (the old one stays usable as a fallback until
    /// <paramref name="oldValidUntil"/>). Returns false if it could not be stored.
    /// </summary>
    bool OnRotateToken(string token, DateTimeOffset? oldValidUntil);

    /// <summary>The server revoked this device.</summary>
    void OnRevoked();
}

/// <summary>How a session ended.</summary>
public sealed record SessionEnd(bool WelcomeReceived, int? CloseCode, string? CloseDescription, Exception? Error);

/// <summary>
/// One connected session: handshake (<c>hello</c>/<c>welcome</c>), heartbeats, request dispatch,
/// stream flow control and debounced <c>changes_available</c> notifications.
/// </summary>
public sealed class AgentSession : IAsyncDisposable
{
    private readonly WebSocketChannel _channel;
    private readonly RequestHandler _handler;
    private readonly ISessionHost _host;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly TimeSpan _handshakeTimeout;
    private readonly TimeSpan _notifyInterval;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastNotified = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _notifyScheduled = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, byte> _requests = new();
    private readonly CancellationTokenSource _cts = new();
    private volatile int _heartbeatSeconds = 30;
    private long _lastReceivedTicks;

    public AgentSession(
        WebSocket socket,
        RequestHandler handler,
        ISessionHost host,
        ILogger? logger = null,
        TimeProvider? time = null,
        TimeSpan? handshakeTimeout = null,
        TimeSpan? notifyInterval = null)
    {
        _channel = new WebSocketChannel(socket);
        _handler = handler;
        _host = host;
        _logger = logger ?? NullLogger.Instance;
        _time = time ?? TimeProvider.System;
        _handshakeTimeout = handshakeTimeout ?? TimeSpan.FromSeconds(30);
        _notifyInterval = notifyInterval ?? TimeSpan.FromSeconds(2);
    }

    public bool Welcomed { get; private set; }

    public IProtocolSender Sender => _channel;

    public int HeartbeatSeconds => _heartbeatSeconds;

    /// <summary>Runs until the connection ends or <paramref name="cancellationToken"/> fires.</summary>
    public async Task<SessionEnd> RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        var token = linked.Token;
        Exception? error = null;
        Task? heartbeat = null;
        try
        {
            await HandshakeAsync(token).ConfigureAwait(false);
            heartbeat = HeartbeatLoopAsync(token);
            await ReceiveLoopAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (ProtocolViolationException ex)
        {
            error = ex;
            Log.ProtocolViolation(_logger, ex.Message);
            await _channel.CloseAsync((WebSocketCloseStatus)CloseCode.ProtocolError, "protocol error", CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or TimeoutException)
        {
            error = ex;
        }
        finally
        {
            await linked.CancelAsync().ConfigureAwait(false);
            _handler.CancelAll();
            if (heartbeat is not null)
            {
                await Swallow(heartbeat).ConfigureAwait(false);
            }

            foreach (var request in _requests.Keys)
            {
                await Swallow(request).ConfigureAwait(false);
            }
        }

        var socket = _channel.Socket;
        return new SessionEnd(Welcomed, (int?)socket.CloseStatus, socket.CloseStatusDescription, error);
    }

    /// <summary>Requests the session to end (closing the socket normally).</summary>
    public async Task StopAsync()
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return;
        }

        try
        {
            await _channel.CloseAsync(WebSocketCloseStatus.NormalClosure, "agent stopping").ConfigureAwait(false);
            await _cts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The session ended concurrently.
        }
    }

    /// <summary>Sends <c>shares_changed</c> with the full share list.</summary>
    public Task SendSharesChangedAsync(IReadOnlyList<Share> shares, CancellationToken cancellationToken = default) =>
        _channel.SendAsync(MessageType.SharesChanged, new SharesChangedBody { Shares = shares }, ProtocolJsonContext.Default.SharesChangedBody, cancellationToken: cancellationToken);

    /// <summary>
    /// Reports that the journal of a share grew. Sent at most every 2 s per share; bursts are
    /// coalesced into one message at the end of the interval.
    /// </summary>
    public void NotifyChanges(string shareId)
    {
        if (!Welcomed || _cts.IsCancellationRequested)
        {
            return;
        }

        if (!_notifyScheduled.TryAdd(shareId, 0))
        {
            return; // already scheduled
        }

        var now = _time.GetUtcNow();
        var due = _lastNotified.TryGetValue(shareId, out var last) ? last + _notifyInterval - now : TimeSpan.Zero;
        _ = SendNotificationAsync(shareId, due < TimeSpan.Zero ? TimeSpan.Zero : due);
    }

    private async Task SendNotificationAsync(string shareId, TimeSpan delay)
    {
        try
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, _time, _cts.Token).ConfigureAwait(false);
            }

            _notifyScheduled.TryRemove(shareId, out _);
            _lastNotified[shareId] = _time.GetUtcNow();
            await _channel.SendAsync(MessageType.ChangesAvailable, new ChangesAvailableBody { ShareId = shareId }, ProtocolJsonContext.Default.ChangesAvailableBody, cancellationToken: _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException or IOException)
        {
            _notifyScheduled.TryRemove(shareId, out _);
        }
    }

    private async Task HandshakeAsync(CancellationToken token)
    {
        var helloId = Envelope.NewId();
        await _channel.SendAsync(MessageType.Hello, _host.CreateHello(), ProtocolJsonContext.Default.HelloBody, id: helloId, cancellationToken: token).ConfigureAwait(false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(_handshakeTimeout);
        Frame? frame;
        try
        {
            frame = await _channel.ReceiveAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("No welcome from the server.");
        }

        if (frame is null)
        {
            return; // closed during handshake (e.g. 4426); the caller reads the close code
        }

        if (frame.Message is not { Type: MessageType.Welcome } welcome || welcome.ReplyTo != helloId)
        {
            throw new ProtocolViolationException("Expected welcome as the first message.");
        }

        var body = ParseBody(welcome, ProtocolJsonContext.Default.WelcomeBody);
        if (!AgentInfo.ProtocolVersions.Contains(body.Protocol))
        {
            throw new ProtocolViolationException($"Server chose unsupported protocol {body.Protocol}.");
        }

        // First, so that the host can already answer the state (e.g. with shares_changed).
        Welcomed = true;
        ApplyState(body);
        Touch();
    }

    private async Task ReceiveLoopAsync(CancellationToken token)
    {
        if (!Welcomed)
        {
            return;
        }

        while (!token.IsCancellationRequested)
        {
            var frame = await _channel.ReceiveAsync(token).ConfigureAwait(false);
            if (frame is null)
            {
                return;
            }

            Touch();
            if (frame.Binary is not null)
            {
                // Upload data (server → agent). Frames of unknown streams (e.g. after a cancel) are dropped.
                _handler.OnBinary(frame.Binary);
                continue;
            }

            await DispatchAsync(frame.Message!, token).ConfigureAwait(false);
        }
    }

    private async Task DispatchAsync(Envelope message, CancellationToken token)
    {
        switch (message.Type)
        {
            case MessageType.HeartbeatAck:
                break;
            case MessageType.SharesState:
                ApplyState(ParseBody(message, ProtocolJsonContext.Default.WelcomeBody));
                break;
            case MessageType.Configure:
                ApplyState(ParseBody(message, ProtocolJsonContext.Default.WelcomeBody));
                await _channel.SendAsync(MessageType.ConfigureAck, new EmptyBody(), ProtocolJsonContext.Default.EmptyBody, message.Id, cancellationToken: token).ConfigureAwait(false);
                break;
            case MessageType.StreamCredit:
                _handler.OnCredit(ParseBody(message, ProtocolJsonContext.Default.StreamCreditBody));
                break;
            case MessageType.StreamCancel:
                _handler.OnCancel(ParseBody(message, ProtocolJsonContext.Default.StreamCancelBody));
                break;
            case MessageType.RotateToken:
                await HandleRotateAsync(message, token).ConfigureAwait(false);
                break;
            case MessageType.Revoked:
                _host.OnRevoked();
                break;
            case MessageType.StreamEnd:
                _handler.OnStreamEnd(message);
                break;
            case MessageType.Error:
                break;
            case var type when RequestHandler.IsRequest(type):
                StartRequest(message, token);
                break;
            default:
                if (message.ReplyTo is null)
                {
                    await _channel.SendErrorAsync(message.Id, ErrorCode.InvalidRequest, $"Unknown message type '{message.Type}'.", cancellationToken: token).ConfigureAwait(false);
                }

                break;
        }
    }

    private async Task HandleRotateAsync(Envelope message, CancellationToken token)
    {
        string? newToken = null;
        DateTimeOffset? oldValidUntil = null;
        if (message.Body.ValueKind == JsonValueKind.Object)
        {
            if (message.Body.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String)
            {
                newToken = t.GetString();
            }

            if (message.Body.TryGetProperty("old_valid_until", out var u) && u.ValueKind == JsonValueKind.String && u.TryGetDateTimeOffset(out var until))
            {
                oldValidUntil = until;
            }
        }

        // The token is persisted (atomically, flushed) before rotate_ack: after a crash in
        // between, the agent reconnects with the new token while the old one is still valid.
        if (string.IsNullOrWhiteSpace(newToken) || !_host.OnRotateToken(newToken, oldValidUntil))
        {
            await _channel.SendErrorAsync(message.Id, ErrorCode.InvalidRequest, "Token could not be stored.", cancellationToken: token).ConfigureAwait(false);
            return;
        }

        await _channel.SendAsync(MessageType.RotateAck, new EmptyBody(), ProtocolJsonContext.Default.EmptyBody, message.Id, cancellationToken: token).ConfigureAwait(false);
    }

    private void StartRequest(Envelope message, CancellationToken token)
    {
        var task = Task.Run(
            async () =>
            {
                try
                {
                    await _handler.HandleAsync(message, _channel, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
                {
                }
#pragma warning disable CA1031 // One failing request must not end the session; it is logged and answered.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    Log.RequestFailed(_logger, message.Type, ex);
                    try
                    {
                        await _channel.SendErrorAsync(message.Id, ErrorCode.AccessDenied, ex.Message, cancellationToken: token).ConfigureAwait(false);
                    }
                    catch (Exception sendError) when (sendError is OperationCanceledException or WebSocketException or ObjectDisposedException)
                    {
                    }
                }
            },
            token);
        _requests[task] = 0;
        _ = task.ContinueWith(t => _requests.TryRemove(t, out _), TaskScheduler.Default);
    }

    private async Task HeartbeatLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(_heartbeatSeconds), _time, token).ConfigureAwait(false);
            var silent = _time.GetUtcNow().UtcTicks - Interlocked.Read(ref _lastReceivedTicks);
            if (silent > TimeSpan.FromSeconds(3 * _heartbeatSeconds).Ticks)
            {
                // Server gone without closing (network loss, sleep): end the session.
                Log.ConnectionStale(_logger);
                _channel.Socket.Abort();
                return;
            }

            await _channel.SendAsync(MessageType.Heartbeat, _host.CreateHeartbeat(), ProtocolJsonContext.Default.HeartbeatBody, cancellationToken: token).ConfigureAwait(false);
        }
    }

    private void ApplyState(WelcomeBody body)
    {
        if (body.HeartbeatInterval is > 0 and <= 3600)
        {
            _heartbeatSeconds = body.HeartbeatInterval.Value;
        }

        _host.OnServerState(body);
    }

    private void Touch() => Interlocked.Exchange(ref _lastReceivedTicks, _time.GetUtcNow().UtcTicks);

    private static T ParseBody<T>(Envelope message, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        try
        {
            return message.Body.ValueKind == JsonValueKind.Object
                ? message.Body.Deserialize(typeInfo) ?? throw new ProtocolViolationException($"Empty {message.Type} body.")
                : throw new ProtocolViolationException($"{message.Type} body must be an object.");
        }
        catch (JsonException ex)
        {
            throw new ProtocolViolationException($"Malformed {message.Type}: {ex.Message}");
        }
    }

    private static async Task Swallow(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Background tasks of a finished session; their errors are irrelevant now.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        await _channel.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
