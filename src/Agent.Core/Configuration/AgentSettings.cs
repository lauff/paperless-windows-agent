using System.Text.Json.Serialization;

namespace PaperlessAgent.Core.Configuration;

/// <summary>Persistent agent settings (<c>settings.json</c>). Contains no secrets.</summary>
public sealed record AgentSettings
{
    /// <summary>Current schema version written by this build.</summary>
    public const int CurrentSchemaVersion = 1;

    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>Base URL of paperless, e.g. <c>https://paperless.example.com/</c>. Null until paired.</summary>
    [JsonPropertyName("server_url")]
    public Uri? ServerUrl { get; init; }

    /// <summary>WebSocket URL returned by pairing; derived from <see cref="ServerUrl"/> when null.</summary>
    [JsonPropertyName("ws_url")]
    public Uri? WebSocketUrl { get; init; }

    /// <summary>Stable device id (<c>d-…</c>), generated once per installation.</summary>
    [JsonPropertyName("device_id")]
    public string DeviceId { get; init; } = NewDeviceId();

    /// <summary>Server-side device number from pairing.</summary>
    [JsonPropertyName("device")]
    public int? ServerDeviceNumber { get; init; }

    [JsonPropertyName("shares")]
    public IReadOnlyList<ShareSettings> Shares { get; init; } = [];

    /// <summary>The only folder the agent ever writes to (new files only). Null = uploads disabled.</summary>
    [JsonPropertyName("upload_target")]
    public string? UploadTarget { get; init; }

    [JsonPropertyName("paused")]
    public bool Paused { get; init; }

    [JsonPropertyName("autostart")]
    public bool Autostart { get; init; } = true;

    /// <summary>
    /// Optional PEM file of a custom CA (self-hosted certificates). Used in addition to,
    /// never instead of, normal certificate validation rules.
    /// </summary>
    [JsonPropertyName("custom_ca_file")]
    public string? CustomCaFile { get; init; }

    /// <summary>Skip cloud placeholder files (OneDrive "files on demand"). Default true.</summary>
    [JsonPropertyName("skip_cloud_placeholders")]
    public bool SkipCloudPlaceholders { get; init; } = true;

    public static string NewDeviceId() => "d-" + Guid.NewGuid().ToString("N");

    /// <summary>WebSocket endpoint to connect to.</summary>
    public Uri? ResolveWebSocketUrl()
    {
        if (WebSocketUrl is not null)
        {
            return WebSocketUrl;
        }

        if (ServerUrl is null)
        {
            return null;
        }

        var builder = new UriBuilder(ServerUrl)
        {
            Scheme = ServerUrl.Scheme == Uri.UriSchemeHttp ? "ws" : "wss",
            Port = ServerUrl.IsDefaultPort ? -1 : ServerUrl.Port,
        };
        var basePath = builder.Path.EndsWith('/') ? builder.Path : builder.Path + "/";
        builder.Path = basePath + "ws/sources/agent/";
        return builder.Uri;
    }
}

/// <summary>A folder the user shares with paperless (read-only).</summary>
public sealed record ShareSettings
{
    /// <summary>Stable id chosen by the agent (<c>s-…</c>).</summary>
    [JsonPropertyName("share_id")]
    public required string ShareId { get; init; }

    /// <summary>Display name.</summary>
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>Native root path, e.g. <c>D:\Documents</c>.</summary>
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    public static string NewShareId() => "s-" + Guid.NewGuid().ToString("N");
}
