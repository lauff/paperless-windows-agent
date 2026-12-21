using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;

namespace PaperlessAgent.Tests.Live;

/// <summary>
/// A real Paperless server (the fork, lauff/paperless-ngx) for the live tests. Configured with
/// <c>PAPERLESS_AGENT_LIVE_URL</c> (for example the loopback address of a local server),
/// <c>PAPERLESS_AGENT_LIVE_USER</c> and <c>PAPERLESS_AGENT_LIVE_PASSWORD</c> (an admin account).
/// Without the URL the live tests are skipped.
/// </summary>
public sealed class LiveServer : IDisposable
{
    public const string UrlVariable = "PAPERLESS_AGENT_LIVE_URL";

    private readonly HttpClient _http;

    private LiveServer(Uri baseUrl, string user, string password)
    {
        BaseUrl = baseUrl;
        _http = new HttpClient { BaseAddress = new Uri(baseUrl, "api/"), Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password)));
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public Uri BaseUrl { get; }

    public static bool IsConfigured => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(UrlVariable));

    public static LiveServer FromEnvironment()
    {
        var url = Environment.GetEnvironmentVariable(UrlVariable)
            ?? throw new InvalidOperationException(UrlVariable + " is not set.");
        if (!url.EndsWith('/'))
        {
            url += "/";
        }

        return new LiveServer(
            new Uri(url),
            Environment.GetEnvironmentVariable("PAPERLESS_AGENT_LIVE_USER") ?? "admin",
            Environment.GetEnvironmentVariable("PAPERLESS_AGENT_LIVE_PASSWORD") ?? string.Empty);
    }

    /// <summary>Creates a pairing code like the sources page does.</summary>
    public async Task<(int Id, string Code, string PairUrl)> CreatePairingCodeAsync()
    {
        var json = await SendAsync(HttpMethod.Post, "sources/agent/pairing-codes/");
        return (json["id"]!.GetValue<int>(), json["code"]!.GetValue<string>(), json["pair_url"]!.GetValue<string>());
    }

    public Task<JsonNode> GetPairingCodeAsync(int id) => SendAsync(HttpMethod.Get, $"sources/agent/pairing-codes/{id}/");

    public async Task<JsonObject?> GetDeviceAsync(int device)
    {
        var json = await SendAsync(HttpMethod.Get, $"sources/agent/devices/{device}/", allowNotFound: true);
        return json as JsonObject;
    }

    public async Task<JsonObject?> GetShareAsync(int device, string shareId)
    {
        var json = await SendAsync(HttpMethod.Get, $"sources/agent/shares/?device={device}");
        var items = json is JsonArray array ? array : json["results"]!.AsArray();
        return items.OfType<JsonObject>().FirstOrDefault(s => s["share_id"]?.GetValue<string>() == shareId);
    }

    public Task<JsonNode> EnableShareAsync(int share, string shortName) =>
        SendAsync(HttpMethod.Post, $"sources/agent/shares/{share}/enable/", new JsonObject { ["short_name"] = shortName });

    public Task<JsonNode> DisableShareAsync(int share) => SendAsync(HttpMethod.Post, $"sources/agent/shares/{share}/disable/");

    public Task<JsonNode> RevokeAsync(int device) => SendAsync(HttpMethod.Post, $"sources/agent/devices/{device}/revoke/");

    /// <summary>Server source directory (<c>src</c> of lauff/paperless-ngx) for the adapter probe.</summary>
    public static string? ServerSource => Environment.GetEnvironmentVariable(ServerSourceVariable) is { Length: > 0 } dir ? dir : null;

    public const string ServerSourceVariable = "PAPERLESS_AGENT_LIVE_SERVER_SRC";

    /// <summary>
    /// Runs <c>adapter_probe.py</c> in the server's Python environment: the fork's
    /// windows_agent adapter talks to the connected agent like the sync and the download proxy do.
    /// </summary>
    public static async Task<JsonObject> ProbeAsync(JsonObject request)
    {
        var src = ServerSource ?? throw new InvalidOperationException(ServerSourceVariable + " is not set.");
        var probe = Path.Combine(AppContext.BaseDirectory, "Live", "adapter_probe.py");
        var start = new ProcessStartInfo("uv")
        {
            WorkingDirectory = src,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in new[] { "run", "--no-sync", "python", probe, request.ToJsonString() })
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start uv.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await process.WaitForExitAsync(timeout.Token);
        var output = await stdout;
        var marker = output.LastIndexOf("@@PROBE@@", StringComparison.Ordinal);
        Assert.True(marker >= 0, $"Probe failed (exit {process.ExitCode}): {output}\n{await stderr}");
        return JsonNode.Parse(output[(marker + "@@PROBE@@".Length)..].Trim())!.AsObject();
    }

    public void Dispose() => _http.Dispose();

    private async Task<JsonNode> SendAsync(HttpMethod method, string path, JsonObject? body = null, bool allowNotFound = false)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            // Buffered (Content-Length): Django does not read chunked request bodies.
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (allowNotFound && response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new JsonObject();
        }

        Assert.True(response.IsSuccessStatusCode, $"{method} {path}: HTTP {(int)response.StatusCode} {text}");
        return string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text)!;
    }
}

/// <summary>A test against a real Paperless server; skipped unless <see cref="LiveServer.UrlVariable"/> is set.</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (!LiveServer.IsConfigured)
        {
            Skip = $"Set {LiveServer.UrlVariable} to run against a real Paperless server.";
        }
    }
}

/// <summary>A test that drives the server's adapter; skipped unless the live server and its source are configured.</summary>
public sealed class LiveAdapterFactAttribute : FactAttribute
{
    public LiveAdapterFactAttribute()
    {
        if (!LiveServer.IsConfigured || LiveServer.ServerSource is null)
        {
            Skip = $"Set {LiveServer.UrlVariable} and {LiveServer.ServerSourceVariable} to drive the server's adapter.";
        }
    }
}
