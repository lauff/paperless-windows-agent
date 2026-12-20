using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;

namespace PaperlessAgent.Core.Connection;

/// <summary>Where and how to connect.</summary>
public sealed record ConnectionTarget(Uri WebSocketUrl, string Token, X509Certificate2? CustomCa = null);

/// <summary>The server refused the upgrade with an HTTP status (401/403 → token rejected).</summary>
public sealed class HandshakeRejectedException(HttpStatusCode status, Exception inner)
    : Exception($"WebSocket handshake rejected with HTTP {(int)status}.", inner)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>Opens the outbound WebSocket: subprotocol, bearer token, system proxy, strict TLS.</summary>
public static class AgentConnector
{
    public static async Task<WebSocket> ConnectAsync(ConnectionTarget target, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!TlsValidation.IsAllowedScheme(target.WebSocketUrl))
        {
            throw new InvalidOperationException("Only wss:// is allowed (ws:// only to localhost for development).");
        }

        var socket = new ClientWebSocket();
        try
        {
            socket.Options.AddSubProtocol(AgentInfo.Subprotocol);
            socket.Options.SetRequestHeader("Authorization", "Bearer " + target.Token);
            socket.Options.SetRequestHeader("User-Agent", "PaperlessAgent/" + AgentInfo.Version);
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
            socket.Options.CollectHttpResponseDetails = true;
            socket.Options.Proxy = WebRequest.DefaultWebProxy;
            if (target.CustomCa is not null)
            {
                var ca = target.CustomCa;
                socket.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) => TlsValidation.Validate(cert, errors, ca);
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            try
            {
                await socket.ConnectAsync(target.WebSocketUrl, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (WebSocketException ex) when (socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new HandshakeRejectedException(socket.HttpStatusCode, ex);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Connecting to {target.WebSocketUrl} timed out.");
            }

            if (socket.SubProtocol != AgentInfo.Subprotocol)
            {
                socket.Abort();
                throw new WebSocketException($"Server did not accept subprotocol {AgentInfo.Subprotocol}.");
            }

            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
