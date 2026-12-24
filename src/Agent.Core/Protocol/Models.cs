using System.Text.Json.Serialization;

namespace PaperlessAgent.Core.Protocol;

/// <summary>A file in a share (protocol "Item").</summary>
public sealed record Item
{
    /// <summary><c>&lt;volume serial&gt;:&lt;file id&gt;</c> in hex, or null without stable ids.</summary>
    [JsonPropertyName("file_id")]
    public string? FileId { get; init; }

    /// <summary>POSIX path relative to the share root with leading <c>/</c>, NFC.</summary>
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("size")]
    public long Size { get; init; }

    [JsonPropertyName("modified")]
    public DateTimeOffset Modified { get; init; }

    [JsonPropertyName("created")]
    public DateTimeOffset? Created { get; init; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; init; }

    [JsonPropertyName("quick_xor_hash")]
    public string? QuickXorHash { get; init; }

    [JsonPropertyName("attributes")]
    public IReadOnlyList<string> Attributes { get; init; } = [];
}

/// <summary>Change kinds of the <c>changes</c> request.</summary>
public static class ChangeKind
{
    public const string Created = "created";
    public const string Modified = "modified";
    public const string Moved = "moved";
    public const string Deleted = "deleted";
}

/// <summary>One entry of <c>changes_result</c>.</summary>
public sealed record Change
{
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("item")]
    public required Item Item { get; init; }

    [JsonPropertyName("old_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OldPath { get; init; }
}

/// <summary>A shared folder as announced in <c>hello</c> and <c>shares_changed</c>.</summary>
public sealed record Share
{
    [JsonPropertyName("share_id")]
    public required string ShareId { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("native_root")]
    public required string NativeRoot { get; init; }

    [JsonPropertyName("file_system")]
    public string? FileSystem { get; init; }

    /// <summary>
    /// What the user allows in this share. Missing while the agent still has to take over the
    /// server's mode after an update.
    /// </summary>
    [JsonPropertyName("mode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mode { get; init; }

    /// <summary>The drive has a recycle bin.</summary>
    [JsonPropertyName("recycle_bin")]
    public bool RecycleBin { get; init; }

    /// <summary>New files are allowed, i.e. any mode but Read Only. For servers without modes.</summary>
    [JsonPropertyName("uploads_allowed")]
    public bool UploadsAllowed { get; init; }
}
