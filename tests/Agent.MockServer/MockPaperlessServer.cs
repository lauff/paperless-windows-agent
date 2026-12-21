using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PaperlessAgent.Core;
using PaperlessAgent.Core.Protocol;

namespace PaperlessAgent.MockServer;

/// <summary>
/// Mock of the paperless side of the agent protocol: <c>POST /api/sources/agent/pair/</c> and
/// <c>/ws/sources/agent/</c> (token, subprotocol and Origin checks, hello/welcome, heartbeat_ack,
/// shares_state). Tests drive requests through <see cref="MockAgentConnection"/>.
/// </summary>
public sealed partial class MockPaperlessServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<TaskCompletionSource<MockAgentConnection>> _waiters = new();
    private int _wrongPairingAttempts;
    private int _nextDevice = 1;

    private MockPaperlessServer(WebApplication app, MockServerOptions options)
    {
        _app = app;
        Options = options;
    }

    public MockServerOptions Options { get; }

    public Uri BaseUrl { get; private set; } = null!;

    public Uri WebSocketUrl => new UriBuilder(BaseUrl) { Scheme = BaseUrl.Scheme == "https" ? "wss" : "ws", Path = "/ws/sources/agent/" }.Uri;

    /// <summary>The most recent connection that completed the handshake.</summary>
    public MockAgentConnection? Current { get; private set; }

    public int ConnectionAttempts;

    public int RejectedAttempts;

    public int CompletedHandshakes;

    /// <summary>Every pairing request body received.</summary>
    public ConcurrentQueue<JsonObject> PairingRequests { get; } = new();

    public static async Task<MockPaperlessServer> StartAsync(MockServerOptions? options = null, int port = 0, bool quiet = true)
    {
        options ??= new MockServerOptions();
        var builder = WebApplication.CreateSlimBuilder();
        if (quiet)
        {
            builder.Logging.ClearProviders();
        }

        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port, listen =>
        {
            if (options.Certificate is not null)
            {
                listen.UseHttps(options.Certificate);
            }
        }));
        var app = builder.Build();
        var server = new MockPaperlessServer(app, options);
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
        app.MapPost("/api/sources/agent/pair/", server.PairAsync);
        app.Map("/ws/sources/agent/", server.AcceptAsync);
        await app.StartAsync().ConfigureAwait(false);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        server.BaseUrl = new Uri(address.Replace("127.0.0.1", "localhost", StringComparison.Ordinal) + "/");
        return server;
    }

    /// <summary>Creates a pairing code (8 chars Crockford Base32, shown as ABCD-EFGH).</summary>
    public string CreatePairingCode()
    {
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        var chars = new char[8];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }

        var code = new string(chars);
        Options.PairingCodes[code] = Interlocked.Increment(ref _nextDevice);
        return code[..4] + "-" + code[4..];
    }

    /// <summary>Adds a valid device token and returns it.</summary>
    public string IssueToken()
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        Options.ValidTokens[token] = 0;
        return token;
    }

    /// <summary>Waits for the next connection that completes the handshake.</summary>
    public async Task<MockAgentConnection> WaitForConnectionAsync(TimeSpan? timeout = null)
    {
        var tcs = new TaskCompletionSource<MockAgentConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiters.Enqueue(tcs);
        return await tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(20)).ConfigureAwait(false);
    }

    private async Task PairAsync(HttpContext context)
    {
        JsonObject? body = null;
        // Like Django under WSGI: a body without Content-Length (chunked) is not read at all.
        if (context.Request.ContentLength is > 0)
        {
            try
            {
                body = await JsonSerializer.DeserializeAsync<JsonObject>(context.Request.Body).ConfigureAwait(false);
            }
            catch (JsonException)
            {
            }
        }

        if (body is not null)
        {
            PairingRequests.Enqueue(body);
        }

        if (Volatile.Read(ref _wrongPairingAttempts) >= Options.PairingRateLimit)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = "60";
            await context.Response.WriteAsJsonAsync(new { detail = "Too many attempts." }).ConfigureAwait(false);
            return;
        }

        // Same validation and error shapes as the fork's PairRequestSerializer / PairView
        // (Django REST framework: field name -> list of messages).
        var deviceId = StringField(body, "device_id");
        var deviceName = StringField(body, "device_name");
        var fieldErrors = new Dictionary<string, string[]>();
        if (deviceId is null || !DeviceIdPattern().IsMatch(deviceId))
        {
            fieldErrors["device_id"] = ["This value does not match the required pattern."];
        }

        if (string.IsNullOrWhiteSpace(deviceName) || deviceName.Length > 256)
        {
            fieldErrors["device_name"] = ["Ensure this field has no more than 256 characters."];
        }

        if (body is null || StringField(body, "code") is null)
        {
            fieldErrors["code"] = ["This field is required."];
        }

        if (fieldErrors.Count > 0)
        {
            Interlocked.Increment(ref _wrongPairingAttempts);
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(fieldErrors).ConfigureAwait(false);
            return;
        }

        var code = StringField(body, "code");
        if (code is null || !Options.PairingCodes.TryRemove(MockServerOptions.NormalizeCode(code), out var device))
        {
            Interlocked.Increment(ref _wrongPairingAttempts);
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { code = new[] { "The pairing code is wrong, expired or already used." } }).ConfigureAwait(false);
            return;
        }

        var token = IssueToken();
        context.Response.StatusCode = StatusCodes.Status201Created;
        await context.Response.WriteAsJsonAsync(new { device_token = token, device, ws_url = (Options.AnnouncedWebSocketUrl ?? WebSocketUrl).ToString() }).ConfigureAwait(false);
    }

    private static string? StringField(JsonObject? body, string name) =>
        body?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    [GeneratedRegex("^[A-Za-z0-9._:-]{1,128}$")]
    private static partial Regex DeviceIdPattern();

    private async Task AcceptAsync(HttpContext context)
    {
        Interlocked.Increment(ref ConnectionAttempts);
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (context.Request.Headers.ContainsKey("Origin"))
        {
            Interlocked.Increment(ref RejectedAttempts);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var auth = context.Request.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.Ordinal) || !Options.ValidTokens.ContainsKey(auth["Bearer ".Length..]))
        {
            Interlocked.Increment(ref RejectedAttempts);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!context.WebSockets.WebSocketRequestedProtocols.Contains(AgentInfo.Subprotocol))
        {
            Interlocked.Increment(ref RejectedAttempts);
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync(AgentInfo.Subprotocol).ConfigureAwait(false);
        var connection = new MockAgentConnection(socket, Options);
        var previous = Current;
        await connection.RunAsync(
            onWelcomed: () =>
            {
                Interlocked.Increment(ref CompletedHandshakes);
                Current = connection;
                if (previous is not null && previous != connection)
                {
                    _ = previous.CloseAsync(CloseCode.Replaced, "replaced");
                }

                while (_waiters.TryDequeue(out var waiter))
                {
                    waiter.TrySetResult(connection);
                }
            },
            context.RequestAborted).ConfigureAwait(false);
    }

    public static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public async ValueTask DisposeAsync()
    {
        if (Current is { } current)
        {
            current.Abort();
        }

        await _app.StopAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }
}
