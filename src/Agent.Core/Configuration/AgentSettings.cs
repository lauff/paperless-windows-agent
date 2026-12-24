using System.Text.Json.Serialization;

namespace PaperlessAgent.Core.Configuration;

/// <summary>Persistent agent settings (<c>settings.json</c>). Contains no secrets.</summary>
public sealed record AgentSettings
{
    /// <summary>Current schema version written by this build.</summary>
    public const int CurrentSchemaVersion = 2;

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

    /// <summary>
    /// Folder for deleted files of drives without a recycle bin; one for all shared folders. Null:
    /// switched off, such files are deleted for good.
    /// </summary>
    [JsonPropertyName("trash_folder")]
    public string? TrashFolder { get; init; }

    /// <summary>Trash folders used before. Files in them can still be restored.</summary>
    [JsonPropertyName("former_trash_folders")]
    public IReadOnlyList<string> FormerTrashFolders { get; init; } = [];

    [JsonPropertyName("paused")]
    public bool Paused { get; init; }

    [JsonPropertyName("autostart")]
    public bool Autostart { get; init; } = true;

    /// <summary>Install new releases automatically (signed by the same publisher). Off: only announce them.</summary>
    [JsonPropertyName("auto_update")]
    public bool AutoUpdate { get; init; } = true;

    /// <summary>
    /// Optional PEM file of a custom CA (self-hosted certificates). Used in addition to,
    /// never instead of, normal certificate validation rules.
    /// </summary>
    [JsonPropertyName("custom_ca_file")]
    public string? CustomCaFile { get; init; }

    /// <summary>Skip cloud placeholder files (OneDrive "files on demand"). Default true.</summary>
    [JsonPropertyName("skip_cloud_placeholders")]
    public bool SkipCloudPlaceholders { get; init; } = true;

    /// <summary>Limit for file data sent to or received from paperless, KiB/s. 0 = unlimited.</summary>
    [JsonPropertyName("bandwidth_limit_kbps")]
    public int BandwidthLimitKbps { get; init; }

    /// <summary>Limit while the connection is metered (mobile data), KiB/s. 0 = unlimited. Default 1024.</summary>
    [JsonPropertyName("metered_bandwidth_limit_kbps")]
    public int MeteredBandwidthLimitKbps { get; init; } = 1024;

    /// <summary>Effective limit in bytes per second (0 = unlimited): the stricter of both limits.</summary>
    public long EffectiveBytesPerSecond(bool metered)
    {
        var limits = new[] { BandwidthLimitKbps, metered ? MeteredBandwidthLimitKbps : 0 }.Where(l => l > 0).ToList();
        return limits.Count == 0 ? 0 : limits.Min() * 1024L;
    }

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

/// <summary>A folder the user shares with Paperless.</summary>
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

    /// <summary>
    /// What Paperless may do in this folder. Null only after the update from a version that had
    /// <see cref="UploadsAllowed"/> instead, until the server's mode was taken over once or the
    /// user selected one.
    /// </summary>
    [JsonPropertyName("mode")]
    public ShareMode? Mode { get; init; }

    /// <summary>
    /// The setting before there were modes. Kept in step with the mode, so that going back to an
    /// older version never allows more than before.
    /// </summary>
    [JsonPropertyName("uploads_allowed")]
    public bool UploadsAllowed { get; init; }

    /// <summary>The mode that applies.</summary>
    [JsonIgnore]
    public ShareMode EffectiveMode => Mode ?? (UploadsAllowed ? ShareMode.UploadOnly : ShareMode.ReadOnly);

    public ShareSettings WithMode(ShareMode mode) =>
        this with { Mode = mode, UploadsAllowed = mode != ShareMode.ReadOnly };

    public static string NewShareId() => "s-" + Guid.NewGuid().ToString("N");
}
