using System.Text.Json;
using System.Text.Json.Serialization;

namespace PaperlessAgent.Core.Protocol;

/// <summary>Message type names (protocol v1).</summary>
public static class MessageType
{
    public const string Hello = "hello";
    public const string Welcome = "welcome";
    public const string Heartbeat = "heartbeat";
    public const string HeartbeatAck = "heartbeat_ack";
    public const string SharesChanged = "shares_changed";
    public const string SharesState = "shares_state";
    public const string ChangesAvailable = "changes_available";
    public const string List = "list";
    public const string ListResult = "list_result";
    public const string Changes = "changes";
    public const string ChangesResult = "changes_result";
    public const string Stat = "stat";
    public const string StatResult = "stat_result";
    public const string Download = "download";
    public const string Upload = "upload";
    public const string UploadReady = "upload_ready";
    public const string UploadResult = "upload_result";
    public const string ListFolder = "list_folder";
    public const string ListFolderResult = "list_folder_result";
    public const string Move = "move";
    public const string MoveResult = "move_result";
    public const string Delete = "delete";
    public const string DeleteResult = "delete_result";
    public const string FindDeleted = "find_deleted";
    public const string FindDeletedResult = "find_deleted_result";
    public const string Restore = "restore";
    public const string RestoreResult = "restore_result";
    public const string Purge = "purge";
    public const string PurgeResult = "purge_result";
    public const string StreamStart = "stream_start";
    public const string StreamEnd = "stream_end";
    public const string StreamCredit = "stream_credit";
    public const string StreamCancel = "stream_cancel";
    public const string Configure = "configure";
    public const string ConfigureAck = "configure_ack";
    public const string RotateToken = "rotate_token";
    public const string RotateAck = "rotate_ack";
    public const string Revoked = "revoked";
    public const string Error = "error";
}

/// <summary>Error codes of the <c>error</c> message.</summary>
public static class ErrorCode
{
    public const string NotFound = "not_found";
    public const string Changed = "changed";
    public const string AccessDenied = "access_denied";
    public const string OutsideShare = "outside_share";
    public const string ShareUnknown = "share_unknown";
    public const string Busy = "busy";
    public const string NoSpace = "no_space";
    public const string UploadNotAllowed = "upload_not_allowed";
    public const string HashMismatch = "hash_mismatch";
    public const string InvalidRequest = "invalid_request";
    public const string NameTaken = "name_taken";
    public const string Locked = "locked";
    public const string ModeNotAllowed = "mode_not_allowed";
    public const string OtherVolume = "other_volume";
    public const string Refused = "refused";
}

/// <summary>WebSocket close codes used by the server.</summary>
public static class CloseCode
{
    public const int ProtocolError = 4400;
    public const int Unauthorized = 4401;
    public const int Replaced = 4409;
    public const int UnsupportedVersion = 4426;
    public const int TooManyAttempts = 4429;
    public const int ServerShutdown = 1001;
}

/// <summary>Protocol limits.</summary>
public static class ProtocolLimits
{
    public const int MaxTextFrameBytes = 1024 * 1024;
    public const int MaxChunkPayload = 256 * 1024;
    public const int InitialCredit = 1024 * 1024;
    public const int BinaryHeaderSize = 20;
}

/// <summary>Every text frame: <c>{"v":1,"type":…,"id":…,"reply_to":…,"body":{…}}</c>.</summary>
public sealed record Envelope
{
    [JsonPropertyName("v")]
    public int Version { get; init; } = 1;

    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("reply_to")]
    public string? ReplyTo { get; init; }

    [JsonPropertyName("body")]
    public JsonElement Body { get; init; }

    public static string NewId() => Guid.NewGuid().ToString();
}

public sealed record HelloBody
{
    [JsonPropertyName("agent_version")]
    public required string AgentVersion { get; init; }

    [JsonPropertyName("protocol")]
    public IReadOnlyList<int> Protocol { get; init; } = [1];

    [JsonPropertyName("device_id")]
    public required string DeviceId { get; init; }

    [JsonPropertyName("os")]
    public string? Os { get; init; }

    [JsonPropertyName("hostname")]
    public string? Hostname { get; init; }

    [JsonPropertyName("shares")]
    public IReadOnlyList<Share> Shares { get; init; } = [];

    /// <summary>The trash folder for drives without a recycle bin; null if switched off.</summary>
    [JsonPropertyName("trash_folder")]
    public string? TrashFolder { get; init; }

    [JsonPropertyName("features")]
    public IReadOnlyList<string> Features { get; init; } = [];

    [JsonPropertyName("max_parallel_streams")]
    public int MaxParallelStreams { get; init; } = 4;
}

public sealed record ShareState
{
    public const string Enabled = "enabled";
    public const string Pending = "pending";
    public const string Disabled = "disabled";

    [JsonPropertyName("share_id")]
    public required string ShareId { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("drive_id")]
    public int? DriveId { get; init; }

    /// <summary>Mode the server has stored; the agent takes it over once after an update.</summary>
    [JsonPropertyName("mode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mode { get; init; }
}

public sealed record ShareHints
{
    [JsonPropertyName("exclude")]
    public IReadOnlyList<string> Exclude { get; init; } = [];
}

/// <summary>Body of <c>welcome</c>, <c>shares_state</c> and (partially) <c>configure</c>.</summary>
public sealed record WelcomeBody
{
    [JsonPropertyName("protocol")]
    public int Protocol { get; init; } = 1;

    [JsonPropertyName("server_version")]
    public string? ServerVersion { get; init; }

    [JsonPropertyName("heartbeat_interval")]
    public int? HeartbeatInterval { get; init; }

    [JsonPropertyName("shares")]
    public IReadOnlyList<ShareState>? Shares { get; init; }

    [JsonPropertyName("hints")]
    public IReadOnlyDictionary<string, ShareHints>? Hints { get; init; }
}

public sealed record SharesChangedBody
{
    [JsonPropertyName("shares")]
    public IReadOnlyList<Share> Shares { get; init; } = [];

    /// <summary>See <see cref="HelloBody.TrashFolder"/>.</summary>
    [JsonPropertyName("trash_folder")]
    public string? TrashFolder { get; init; }
}

public sealed record HeartbeatBody
{
    [JsonPropertyName("queued_changes")]
    public int QueuedChanges { get; init; }

    [JsonPropertyName("hashing_pending")]
    public int HashingPending { get; init; }

    [JsonPropertyName("paused")]
    public bool Paused { get; init; }
}

public sealed record ChangesAvailableBody
{
    [JsonPropertyName("share_id")]
    public required string ShareId { get; init; }
}

public sealed record ListRequest
{
    [JsonPropertyName("share_id")]
    public string? ShareId { get; init; }

    [JsonPropertyName("page_token")]
    public string? PageToken { get; init; }

    [JsonPropertyName("page_size")]
    public int? PageSize { get; init; }
}

public sealed record ListResultBody
{
    [JsonPropertyName("items")]
    public IReadOnlyList<Item> Items { get; init; } = [];

    [JsonPropertyName("page_token")]
    public string? PageToken { get; init; }

    [JsonPropertyName("cursor")]
    public string? Cursor { get; init; }
}

public sealed record ChangesRequest
{
    [JsonPropertyName("share_id")]
    public string? ShareId { get; init; }

    [JsonPropertyName("cursor")]
    public string? Cursor { get; init; }

    [JsonPropertyName("limit")]
    public int? Limit { get; init; }
}

public sealed record ChangesResultBody
{
    [JsonPropertyName("changes")]
    public IReadOnlyList<Change> Changes { get; init; } = [];

    [JsonPropertyName("cursor")]
    public string? Cursor { get; init; }

    [JsonPropertyName("has_more")]
    public bool HasMore { get; init; }

    [JsonPropertyName("reset")]
    public bool Reset { get; init; }
}

public sealed record StatRequest
{
    [JsonPropertyName("share_id")]
    public string? ShareId { get; init; }

    [JsonPropertyName("path")]
    public string? Path { get; init; }

    [JsonPropertyName("file_id")]
    public string? FileId { get; init; }
}

public sealed record StatResultBody
{
    [JsonPropertyName("exists")]
    public bool Exists { get; init; }

    [JsonPropertyName("item")]
    public Item? Item { get; init; }
}

public sealed record ByteRange
{
    [JsonPropertyName("start")]
    public long Start { get; init; }

    [JsonPropertyName("end")]
    public long? End { get; init; }
}

public sealed record DownloadRequest
{
    [JsonPropertyName("share_id")]
    public string? ShareId { get; init; }

    [JsonPropertyName("path")]
    public string? Path { get; init; }

    [JsonPropertyName("file_id")]
    public string? FileId { get; init; }

    [JsonPropertyName("range")]
    public ByteRange? Range { get; init; }
}

public sealed record StreamStartBody
{
    [JsonPropertyName("size")]
    public long Size { get; init; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; init; }

    [JsonPropertyName("modified")]
    public DateTimeOffset Modified { get; init; }
}

public sealed record StreamEndBody
{
    /// <summary>Set by the server on upload streams (alternative to <c>reply_to</c> = upload request id).</summary>
    [JsonPropertyName("stream_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StreamId { get; init; }

    [JsonPropertyName("bytes")]
    public long Bytes { get; init; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; init; }
}

public sealed record UploadRequest
{
    /// <summary>The share to create the file in; it must allow uploads.</summary>
    [JsonPropertyName("share_id")]
    public string? ShareId { get; init; }

    /// <summary>Protocol path of the folder below the share root (<c>/</c> = the root itself).</summary>
    [JsonPropertyName("folder")]
    public string? Folder { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("size")]
    public long Size { get; init; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; init; }

    /// <summary><c>fail</c>: a taken name is answered with <c>name_taken</c> instead of picking another one.</summary>
    [JsonPropertyName("conflict")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Conflict { get; init; }
}

public sealed record UploadReadyBody
{
    [JsonPropertyName("stream_id")]
    public required string StreamId { get; init; }
}

public sealed record UploadResultBody
{
    /// <summary>Protocol path of the created file, relative to the share root.</summary>
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("item")]
    public required Item Item { get; init; }
}

public sealed record ListFolderRequest
{
    [JsonPropertyName("share_id")]
    public string? ShareId { get; init; }

    [JsonPropertyName("folder")]
    public string? Folder { get; init; }

    [JsonPropertyName("page_token")]
    public string? PageToken { get; init; }

    [JsonPropertyName("page_size")]
    public int? PageSize { get; init; }
}

public sealed record ListFolderResultBody
{
    [JsonPropertyName("items")]
    public IReadOnlyList<Item> Items { get; init; } = [];

    [JsonPropertyName("page_token")]
    public string? PageToken { get; init; }
}

public sealed record MoveRequest
{
    [JsonPropertyName("share_id")]
    public string? ShareId { get; init; }

    [JsonPropertyName("path")]
    public string? Path { get; init; }

    [JsonPropertyName("file_id")]
    public string? FileId { get; init; }

    [JsonPropertyName("size")]
    public long? Size { get; init; }

    [JsonPropertyName("modified")]
    public DateTimeOffset? Modified { get; init; }

    /// <summary>The share to move the file to; null = the same share.</summary>
    [JsonPropertyName("target_share_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetShareId { get; init; }

    [JsonPropertyName("folder")]
    public string? Folder { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }
}

public sealed record MoveResultBody
{
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("item")]
    public required Item Item { get; init; }
}

/// <summary>Why the server wants a file removed; decides which mode is needed.</summary>
public static class DeleteReason
{
    /// <summary>The same content was verified in another place, so this completes a move.</summary>
    public const string Moved = "moved";

    /// <summary>Takes back an upload of this agent whose move was not completed.</summary>
    public const string UndoUpload = "undo_upload";

    /// <summary>The document was deleted in Paperless.</summary>
    public const string Document = "document";

    /// <summary>A move ended in a folder that already had a file with this content.</summary>
    public const string Identical = "identical";
}

public sealed record DeleteRequest
{
    [JsonPropertyName("share_id")]
    public string? ShareId { get; init; }

    [JsonPropertyName("path")]
    public string? Path { get; init; }

    [JsonPropertyName("file_id")]
    public string? FileId { get; init; }

    [JsonPropertyName("size")]
    public long? Size { get; init; }

    [JsonPropertyName("modified")]
    public DateTimeOffset? Modified { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }
}

public sealed record DeleteResultBody
{
    public const string RecycleBin = "recycle_bin";
    public const string TrashFolder = "trash_folder";
    public const string Deleted = "deleted";

    /// <summary>
    /// Where the file is now: <c>recycle_bin</c>, <c>trash_folder</c>, or <c>deleted</c> for good. In
    /// <c>find_deleted_result</c> null if it is in neither.
    /// </summary>
    [JsonPropertyName("location")]
    public required string? Location { get; init; }

    /// <summary>Path in the trash folder. The other values describe the file there.</summary>
    [JsonPropertyName("trash_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TrashPath { get; init; }

    [JsonPropertyName("file_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FileId { get; init; }

    [JsonPropertyName("size")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Size { get; init; }

    [JsonPropertyName("modified")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Modified { get; init; }
}

/// <summary>Asks where a file is that was deleted at a path, e.g. after a lost answer.</summary>
public sealed record FindDeletedRequest
{
    [JsonPropertyName("share_id")]
    public string? ShareId { get; init; }

    [JsonPropertyName("path")]
    public string? Path { get; init; }

    [JsonPropertyName("file_id")]
    public string? FileId { get; init; }

    [JsonPropertyName("size")]
    public long? Size { get; init; }

    [JsonPropertyName("modified")]
    public DateTimeOffset? Modified { get; init; }
}

/// <summary>Puts a deleted file back into its share.</summary>
public sealed record RestoreRequest
{
    [JsonPropertyName("share_id")]
    public string? ShareId { get; init; }

    /// <summary>Path in the trash folder; null = the file is in the recycle bin.</summary>
    [JsonPropertyName("trash_path")]
    public string? TrashPath { get; init; }

    [JsonPropertyName("file_id")]
    public string? FileId { get; init; }

    [JsonPropertyName("size")]
    public long? Size { get; init; }

    [JsonPropertyName("modified")]
    public DateTimeOffset? Modified { get; init; }

    [JsonPropertyName("folder")]
    public string? Folder { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }
}

/// <summary>Deletes a file from the trash folder for good.</summary>
public sealed record PurgeRequest
{
    [JsonPropertyName("share_id")]
    public string? ShareId { get; init; }

    [JsonPropertyName("trash_path")]
    public string? TrashPath { get; init; }

    [JsonPropertyName("file_id")]
    public string? FileId { get; init; }

    [JsonPropertyName("size")]
    public long? Size { get; init; }

    [JsonPropertyName("modified")]
    public DateTimeOffset? Modified { get; init; }
}

public sealed record StreamCreditBody
{
    [JsonPropertyName("stream_id")]
    public required string StreamId { get; init; }

    [JsonPropertyName("bytes")]
    public long Bytes { get; init; }
}

public sealed record StreamCancelBody
{
    [JsonPropertyName("stream_id")]
    public required string StreamId { get; init; }
}

public sealed record ErrorBody
{
    [JsonPropertyName("code")]
    public required string Code { get; init; }

    [JsonPropertyName("message")]
    public string? Message { get; init; }

    [JsonPropertyName("retry_after")]
    public int? RetryAfter { get; init; }
}

public sealed record EmptyBody;
