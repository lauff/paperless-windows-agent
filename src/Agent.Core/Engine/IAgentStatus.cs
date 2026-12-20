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
    int Files);

/// <summary>Snapshot of the engine state for the tray (ADR 0001: the only UI-facing view).</summary>
public sealed record AgentStatusSnapshot(
    ConnectionStatus Connection,
    bool Paused,
    bool Paired,
    int PendingHashes,
    IReadOnlyList<ShareStatus> Shares,
    string? UploadTarget,
    Uri? ServerUrl,
    string? SettingsError,
    DateTimeOffset? LastSync);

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

    /// <summary>Replaces the share list (adds, removes, renames). Nothing on disk changes.</summary>
    Task SetSharesAsync(IReadOnlyList<Configuration.ShareSettings> shares);

    /// <summary>Sets or clears the upload target folder.</summary>
    Task SetUploadTargetAsync(string? folder);

    /// <summary>Pairs with paperless using a pasted pairing link or URL + code.</summary>
    Task<Pairing.PairingResult> PairAsync(Uri serverUrl, string code, CancellationToken cancellationToken = default);

    /// <summary>Deletes the local token and disconnects.</summary>
    Task UnpairAsync();

    /// <summary>Reconnect now (network change, resume from sleep).</summary>
    void ReconnectNow();

    /// <summary>The PC woke up from sleep or hibernation: reconnect and rescan all shares.</summary>
    void NotifyResumed();

    /// <summary>Writes the diagnostics zip (logs, settings without secrets, status, index statistics).</summary>
    Task ExportDiagnosticsAsync(string zipPath);
}
