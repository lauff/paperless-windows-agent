using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PaperlessAgent.Core.Handlers;
using PaperlessAgent.Core.Protocol;

namespace PaperlessAgent.Core.Connection;

/// <summary>Connection state as shown in the tray.</summary>
public enum ConnectionState
{
    Stopped,

    /// <summary>No token or the server rejected it (<c>4401</c>, HTTP 401/403, <c>revoked</c>).</summary>
    PairingRequired,
    Connecting,
    Connected,

    /// <summary>Waiting before the next attempt.</summary>
    Offline,

    /// <summary>Server needs a newer protocol (<c>4426</c>).</summary>
    UpdateRequired,
}

public sealed record ConnectionStatus(
    ConnectionState State,
    DateTimeOffset? Since = null,
    string? LastError = null,
    DateTimeOffset? NextAttempt = null);

/// <summary>What the client needs from the rest of the agent.</summary>
public interface IAgentClientHost : ISessionHost
{
    /// <summary>Current target, or null when not paired.</summary>
    ConnectionTarget? GetTarget();

    /// <summary>The server rejected the token permanently.</summary>
    void OnUnauthorized();

    /// <summary>
    /// The server rejected the token: switches back to the token before the last rotation if its
    /// grace period has not ended. Returns true if the agent should retry with it.
    /// </summary>
    bool TryRestorePreviousToken();
}

/// <summary>
/// Keeps one connection to paperless alive: connects, runs a session, reconnects with
/// exponential backoff (1 s … 5 min, jitter). No reconnect after <c>4401</c> until paired again;
/// "update required" after <c>4426</c>. <see cref="ReconnectNow"/> skips the wait (network change,
/// resume from sleep).
/// </summary>
public sealed class AgentClient : IAsyncDisposable
{
    private readonly IAgentClientHost _host;
    private readonly RequestHandler _handler;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Backoff _backoff;
    private readonly TimeSpan _connectTimeout;
    private readonly Lock _gate = new();
    private CancellationTokenSource _wake = new();
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private AgentSession? _session;
    private ConnectionStatus _status = new(ConnectionState.Stopped);

    public AgentClient(
        IAgentClientHost host,
        RequestHandler handler,
        ILogger<AgentClient>? logger = null,
        TimeProvider? time = null,
        Backoff? backoff = null,
        TimeSpan? connectTimeout = null)
    {
        _host = host;
        _handler = handler;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _time = time ?? TimeProvider.System;
        _backoff = backoff ?? new Backoff();
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(30);
    }

    public event Action<ConnectionStatus>? StatusChanged;

    public ConnectionStatus Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    /// <summary>The current session, if connected (for notifications).</summary>
    public AgentSession? Session => _session is { Welcomed: true } s ? s : null;

    public void Start()
    {
        lock (_gate)
        {
            if (_loop is not null)
            {
                return;
            }

            _stop = new CancellationTokenSource();
            _loop = Task.Run(() => RunAsync(_stop.Token));
        }
    }

    public async Task StopAsync()
    {
        Task? loop;
        lock (_gate)
        {
            loop = _loop;
            _loop = null;
        }

        if (loop is null)
        {
            return;
        }

        if (_session is { } session)
        {
            await session.StopAsync().ConfigureAwait(false);
        }

        await _stop!.CancelAsync().ConfigureAwait(false);
        try
        {
            await loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _stop.Dispose();
        _stop = null;
        SetStatus(new ConnectionStatus(ConnectionState.Stopped, _time.GetUtcNow()));
    }

    /// <summary>
    /// Skips the current backoff wait (network available again, resume, re-paired, settings
    /// changed). With <paramref name="dropCurrent"/> an existing session is closed first.
    /// </summary>
    public void ReconnectNow(bool dropCurrent = false)
    {
        if (dropCurrent && _session is { } session)
        {
            session.StopAsync().ContinueWith(_ => { }, TaskScheduler.Default);
        }

        CancellationTokenSource old;
        lock (_gate)
        {
            old = _wake;
            _wake = new CancellationTokenSource();
        }

        old.Cancel();
        old.Dispose();
    }

    /// <summary>Forwards a journal growth to the server (debounced by the session).</summary>
    public void NotifyChanges(string shareId) => Session?.NotifyChanges(shareId);

    /// <summary>Sends the current share list if connected.</summary>
    public async Task SendSharesChangedAsync(IReadOnlyList<Share> shares)
    {
        if (Session is { } session)
        {
            try
            {
                await session.SendSharesChangedAsync(shares).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    private async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var target = _host.GetTarget();
            if (target is null)
            {
                SetStatus(new ConnectionStatus(ConnectionState.PairingRequired, _time.GetUtcNow()));
                await WaitAsync(Timeout.InfiniteTimeSpan, stop).ConfigureAwait(false);
                continue;
            }

            SetStatus(new ConnectionStatus(ConnectionState.Connecting, _time.GetUtcNow()));
            TimeSpan? minimumDelay = null;
            string? error;
            int? closeCode = null;
            string? closeDescription = null;
            try
            {
                var socket = await AgentConnector.ConnectAsync(target, _connectTimeout, stop).ConfigureAwait(false);
                var session = new AgentSession(socket, _handler, new ConnectedNotifier(this, _host), _logger, _time);
                await using (session.ConfigureAwait(false))
                {
                    _session = session;
                    var end = await session.RunAsync(stop).ConfigureAwait(false);
                    _session = null;
                    if (end.WelcomeReceived)
                    {
                        _backoff.Reset();
                    }

                    closeCode = end.CloseCode;
                    closeDescription = end.CloseDescription;
                    error = end.Error?.Message;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (HandshakeRejectedException)
            {
                closeCode = CloseCode.Unauthorized;
                error = "Token rejected.";
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or TimeoutException
                                           or System.Net.Http.HttpRequestException or InvalidOperationException
                                           or System.Security.Authentication.AuthenticationException)
            {
                error = ex.Message;
            }

            if (stop.IsCancellationRequested)
            {
                return;
            }

            switch (closeCode)
            {
                case CloseCode.Unauthorized when _host.TryRestorePreviousToken():
                    Log.TokenFallback(_logger);
                    continue;
                case CloseCode.Unauthorized:
                    Log.Unauthorized(_logger);
                    _host.OnUnauthorized();
                    SetStatus(new ConnectionStatus(ConnectionState.PairingRequired, _time.GetUtcNow(), error));
                    await WaitAsync(Timeout.InfiniteTimeSpan, stop).ConfigureAwait(false);
                    continue;
                case CloseCode.UnsupportedVersion:
                    Log.UpdateRequired(_logger);
                    SetStatus(new ConnectionStatus(ConnectionState.UpdateRequired, _time.GetUtcNow(), error));
                    await WaitAsync(Timeout.InfiniteTimeSpan, stop).ConfigureAwait(false);
                    continue;
                case CloseCode.TooManyAttempts:
                    minimumDelay = TimeSpan.FromMinutes(1);
                    break;
                case CloseCode.Replaced:
                    minimumDelay = TimeSpan.FromSeconds(30);
                    break;
            }

            var delay = _backoff.Next(minimumDelay);
            Log.Disconnected(_logger, target.WebSocketUrl, closeCode, closeDescription, error, delay);
            SetStatus(new ConnectionStatus(ConnectionState.Offline, _time.GetUtcNow(), string.IsNullOrWhiteSpace(closeDescription) ? error : closeDescription, _time.GetUtcNow() + delay));
            await WaitAsync(delay, stop).ConfigureAwait(false);
        }
    }

    private async Task WaitAsync(TimeSpan delay, CancellationToken stop)
    {
        CancellationToken wake;
        lock (_gate)
        {
            wake = _wake.Token;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, wake);
        try
        {
            await Task.Delay(delay, _time, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            // Woken up early.
        }
    }

    private void SetStatus(ConnectionStatus status)
    {
        lock (_gate)
        {
            if (_status.State == status.State && _status.LastError == status.LastError && status.State != ConnectionState.Offline)
            {
                return;
            }

            _status = status;
        }

        StatusChanged?.Invoke(status);
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        _wake.Dispose();
    }

    /// <summary>Marks the client connected once the welcome arrived.</summary>
    private sealed class ConnectedNotifier(AgentClient client, IAgentClientHost host) : ISessionHost
    {
        public HelloBody CreateHello() => host.CreateHello();

        public HeartbeatBody CreateHeartbeat() => host.CreateHeartbeat();

        public void OnServerState(WelcomeBody state)
        {
            host.OnServerState(state);
            if (client.Status.State != ConnectionState.Connected)
            {
                client.SetStatus(new ConnectionStatus(ConnectionState.Connected, client._time.GetUtcNow()));
                if (host.GetTarget() is { } target)
                {
                    Log.Connected(client._logger, target.WebSocketUrl);
                }
            }
        }

        public bool OnRotateToken(string token, DateTimeOffset? oldValidUntil) => host.OnRotateToken(token, oldValidUntil);

        public void OnRevoked() => host.OnRevoked();
    }
}
