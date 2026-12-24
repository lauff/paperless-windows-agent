using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Connection;
using PaperlessAgent.Core.Indexing;

namespace PaperlessAgent.Core.Engine;

/// <summary>Per-share status shown in the tray.</summary>
public sealed record ShareStatus(
    string ShareId,
    string Name,
    string Path,
    string? ServerState,
    ShareIndexState? IndexState,
    int Files,
    ShareMode Mode = ShareMode.ReadOnly,
    bool RecycleBin = true);

/// <summary>Why a trash folder was not accepted.</summary>
public enum TrashFolderProblem
{
    None,

    /// <summary>Not a full path, or a folder inside a trash folder.</summary>
    Invalid,

    /// <summary>The agent cannot create files there.</summary>
    NotWritable,
}

/// <summary>Snapshot of the engine state for the tray (ADR 0001: the only UI-facing view).</summary>
public sealed record AgentStatusSnapshot(
    ConnectionStatus Connection,
    bool Paused,
    bool Paired,
    int PendingHashes,
    IReadOnlyList<ShareStatus> Shares,
    Uri? ServerUrl,
    string? SettingsError,
    DateTimeOffset? LastSync,
    Updates.UpdateState? Update = null,
    bool AutoUpdate = true,
    string? TrashFolder = null);

/// <summary>Read side of the engine for the tray. In-process today; a named pipe for a future service.</summary>
public interface IAgentStatus
{
    AgentStatusSnapshot GetStatus();

    /// <summary>Raised when anything in the snapshot may have changed.</summary>
    event Action? StatusChanged;
}

/// <summary>Write side of the engine for the tray.</summary>
public interface IAgentControl
{
    Task SetPausedAsync(bool paused);

    /// <summary>
    /// Replaces the share list (adds, removes, renames). Known shares keep their mode, new ones are
    /// Read Only unless one is given. Nothing on disk changes.
    /// </summary>
    Task SetSharesAsync(IReadOnlyList<Configuration.ShareSettings> shares);

    /// <summary>Sets what Paperless may do in a share. Nothing on disk changes.</summary>
    Task SetModeAsync(string shareId, ShareMode mode);

    /// <summary>
    /// Sets the trash folder for drives without a recycle bin, one for all shares; null switches it
    /// off. Creates the folder if needed. Files in the former one stay there and can still be restored.
    /// </summary>
    Task<TrashFolderProblem> SetTrashFolderAsync(string? path);

    /// <summary>Pairs with paperless using a pasted pairing link or URL + code.</summary>
    Task<Pairing.PairingResult> PairAsync(Uri serverUrl, string code, CancellationToken cancellationToken = default);

    /// <summary>Deletes the local token and disconnects.</summary>
    Task UnpairAsync();

    /// <summary>Reconnect now (network change, resume from sleep).</summary>
    void ReconnectNow();

    /// <summary>The PC woke up from sleep or hibernation: reconnect and rescan all shares.</summary>
    void NotifyResumed();

    /// <summary>Turns automatic installation of new releases on or off.</summary>
    Task SetAutoUpdateAsync(bool enabled);

    /// <summary>Checks for a new release now (and installs it if auto-update is on).</summary>
    void CheckForUpdates();

    /// <summary>Writes the diagnostics zip (logs, settings without secrets, status, index statistics).</summary>
    Task ExportDiagnosticsAsync(string zipPath);
}
