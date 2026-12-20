using System.Net;
using System.Net.Http.Json;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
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
            response = await http.PostAsJsonAsync(endpoint, body, PairingJsonContext.Default.PairingRequestBody, cancellationToken).ConfigureAwait(false);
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
                    Uri? ws = null;
                    if (payload!.WebSocketUrl is { } wsText && Uri.TryCreate(wsText, UriKind.Absolute, out var parsed))
                    {
                        ws = parsed;
                    }

                    return new PairingResult(PairingOutcome.Success, payload.DeviceToken, payload.Device, ws);
                case HttpStatusCode.TooManyRequests:
                    return new PairingResult(PairingOutcome.RateLimited, RetryAfter: response.Headers.RetryAfter?.Delta, Detail: payload?.Detail);
                case HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.Forbidden:
                    return new PairingResult(PairingOutcome.InvalidCode, Detail: payload?.Detail);
                default:
                    return new PairingResult(PairingOutcome.ServerError, Detail: $"HTTP {(int)response.StatusCode}");
            }
        }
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
