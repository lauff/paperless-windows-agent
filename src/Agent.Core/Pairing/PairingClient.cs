using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using PaperlessAgent.Core.Connection;

namespace PaperlessAgent.Core.Pairing;

public enum PairingOutcome
{
    Success,
    InvalidCode,
    RateLimited,
    TlsError,
    Unreachable,
    InsecureUrl,
    ServerError,
}

public sealed record PairingResult(
    PairingOutcome Outcome,
    string? DeviceToken = null,
    int? Device = null,
    Uri? WebSocketUrl = null,
    TimeSpan? RetryAfter = null,
    string? Detail = null)
{
    public bool Succeeded => Outcome == PairingOutcome.Success;
}

public sealed record PairingRequestBody
{
    [JsonPropertyName("code")]
    public required string Code { get; init; }

    [JsonPropertyName("device_id")]
    public required string DeviceId { get; init; }

    [JsonPropertyName("device_name")]
    public required string DeviceName { get; init; }

    [JsonPropertyName("agent_version")]
    public required string AgentVersion { get; init; }
}

public sealed record PairingResponseBody
{
    [JsonPropertyName("device_token")]
    public string? DeviceToken { get; init; }

    [JsonPropertyName("device")]
    public int? Device { get; init; }

    [JsonPropertyName("ws_url")]
    public string? WebSocketUrl { get; init; }

    [JsonPropertyName("detail")]
    public string? Detail { get; init; }

    /// <summary>Django REST framework validation errors: field name → list of messages.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? FieldErrors { get; set; }
}

[JsonSerializable(typeof(PairingRequestBody))]
[JsonSerializable(typeof(PairingResponseBody))]
internal sealed partial class PairingJsonContext : JsonSerializerContext;

/// <summary><c>POST /api/sources/agent/pair/</c>: exchanges a pairing code for a device token.</summary>
public sealed class PairingClient
{
    private readonly Func<X509Certificate2?, HttpMessageHandler> _handlerFactory;

    public PairingClient(Func<X509Certificate2?, HttpMessageHandler>? handlerFactory = null)
    {
        _handlerFactory = handlerFactory ?? CreateHandler;
    }

    public async Task<PairingResult> PairAsync(
        Uri serverUrl,
        string code,
        string deviceId,
        string deviceName,
        X509Certificate2? customCa = null,
        CancellationToken cancellationToken = default)
    {
        if (!TlsValidation.IsAllowedScheme(serverUrl))
        {
            return new PairingResult(PairingOutcome.InsecureUrl);
        }

        using var handler = _handlerFactory(customCa);
        using var http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PaperlessAgent/" + AgentInfo.Version);
        var endpoint = new Uri(serverUrl, "api/sources/agent/pair/");
        var body = new PairingRequestBody { Code = code, DeviceId = deviceId, DeviceName = deviceName, AgentVersion = AgentInfo.Version };

        HttpResponseMessage response;
        try
        {
            // Buffered with Content-Length: JsonContent streams the body chunked, which Django
            // (WSGI and the dev server) does not read; the request would arrive without fields.
            using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, PairingJsonContext.Default.PairingRequestBody));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            response = await http.PostAsync(endpoint, content, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.InnerException is AuthenticationException)
        {
            return new PairingResult(PairingOutcome.TlsError, Detail: ex.InnerException.Message);
        }
        catch (HttpRequestException ex)
        {
            return new PairingResult(PairingOutcome.Unreachable, Detail: ex.Message);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PairingResult(PairingOutcome.Unreachable, Detail: "Timeout");
        }

        using (response)
        {
            PairingResponseBody? payload = null;
            try
            {
                payload = await response.Content.ReadFromJsonAsync(PairingJsonContext.Default.PairingResponseBody, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException or InvalidOperationException)
            {
            }

            switch (response.StatusCode)
            {
                case HttpStatusCode.Created or HttpStatusCode.OK when !string.IsNullOrWhiteSpace(payload?.DeviceToken):
                    return new PairingResult(PairingOutcome.Success, payload!.DeviceToken, payload.Device, AcceptWebSocketUrl(payload.WebSocketUrl));
                case HttpStatusCode.TooManyRequests:
                    return new PairingResult(PairingOutcome.RateLimited, RetryAfter: response.Headers.RetryAfter?.Delta, Detail: payload?.Detail);
                case HttpStatusCode.BadRequest when payload?.FieldErrors is { Count: > 0 } errors && !errors.ContainsKey("code"):
                    // The server rejected another field (device id, name, version): not the user's code.
                    return new PairingResult(PairingOutcome.ServerError, Detail: "HTTP 400: " + string.Join(", ", errors.Keys));
                case HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.Forbidden:
                    return new PairingResult(PairingOutcome.InvalidCode, Detail: payload?.Detail ?? FirstMessage(payload?.FieldErrors, "code"));
                default:
                    return new PairingResult(PairingOutcome.ServerError, Detail: $"HTTP {(int)response.StatusCode}");
            }
        }
    }

    /// <summary>
    /// The server derives <c>ws_url</c> from its public URL. Behind a TLS-terminating proxy without
    /// <c>PAPERLESS_URL</c> it may announce an unencrypted URL; such a URL is ignored (except on
    /// loopback) and the agent derives <c>wss://</c> from the server URL it paired with instead.
    /// </summary>
    internal static Uri? AcceptWebSocketUrl(string? text) =>
        text is not null
        && Uri.TryCreate(text, UriKind.Absolute, out var parsed)
        && parsed.Scheme is "wss" or "ws"
        && TlsValidation.IsAllowedScheme(parsed)
            ? parsed
            : null;

    private static string? FirstMessage(Dictionary<string, JsonElement>? errors, string field)
    {
        if (errors is null || !errors.TryGetValue(field, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Array when value.GetArrayLength() > 0 && value[0].ValueKind == JsonValueKind.String => value[0].GetString(),
            _ => null,
        };
    }

    private static SocketsHttpHandler CreateHandler(X509Certificate2? customCa)
    {
        var handler = new SocketsHttpHandler { UseProxy = true, Proxy = WebRequest.DefaultWebProxy };
        if (customCa is not null)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) => TlsValidation.Validate(cert, errors, customCa);
        }

        return handler;
    }
}
