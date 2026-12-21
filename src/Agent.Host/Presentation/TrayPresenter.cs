using System.Globalization;
using PaperlessAgent.Core.Connection;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.Core.Indexing;
using PaperlessAgent.Core.Protocol;
using K = PaperlessAgent.Host.Presentation.Strings.Keys;

namespace PaperlessAgent.Host.Presentation;

/// <summary>Icon state of the tray.</summary>
public enum TrayState
{
    Connected,
    Syncing,
    Paused,
    Offline,
    Error,
    PairingRequired,
}

/// <summary>Everything the tray shows, computed from an engine snapshot.</summary>
public sealed record TrayView(
    TrayState State,
    string Tooltip,
    string StatusLine,
    string DetailLine,
    string FoldersLine,
    bool CanPause,
    bool Paused,
    bool Paired,
    Uri? PaperlessUrl);

/// <summary>Pure mapping from <see cref="AgentStatusSnapshot"/> to what the tray displays (testable without UI).</summary>
public static class TrayPresenter
{
    /// <summary>Windows limits notification area tooltips to 127 characters.</summary>
    public const int MaxTooltipLength = 127;

    public static TrayView Present(AgentStatusSnapshot status, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(status);
        var state = ComputeState(status);
        var stateText = state switch
        {
            TrayState.Connected => Strings.Get(K.StateConnected),
            TrayState.Syncing => Strings.Get(K.StateSyncing),
            TrayState.Paused => Strings.Get(K.StatePaused),
            TrayState.PairingRequired => Strings.Get(K.StatePairingRequired),
            TrayState.Error when status.Connection.State == ConnectionState.UpdateRequired => Strings.Get(K.StateUpdateRequired),
            TrayState.Error => Strings.Get(K.StateError),
            _ when status.Connection.State == ConnectionState.Connecting => Strings.Get(K.StateConnecting),
            _ => Strings.Get(K.StateOffline),
        };

        var detail = status.PendingHashes > 0
            ? Strings.Format(K.StatusHashesPending, status.PendingHashes)
            : Strings.Get(K.StatusAllHashed);
        if (state == TrayState.Offline && status.Connection.NextAttempt is { } next && next > now)
        {
            detail = Strings.Format(K.StatusNextAttempt, next.ToLocalTime().ToString("t", Strings.Culture ?? CultureInfo.CurrentCulture));
            if (OfflineReason(status.Connection.LastError) is { } reason)
            {
                detail = reason + " · " + detail;
            }
        }

        var lastSync = status.LastSync is { } last
            ? Strings.Format(K.StatusLastSync, last.ToLocalTime().ToString("g", Strings.Culture ?? CultureInfo.CurrentCulture))
            : Strings.Get(K.StatusNeverSynced);
        var folders = Strings.Format(K.StatusFolders, status.Shares.Count, status.Shares.Sum(s => s.Files));

        var tooltip = $"{Strings.Get(K.AppName)}: {stateText}\n{detail}";
        if (tooltip.Length > MaxTooltipLength)
        {
            tooltip = tooltip[..(MaxTooltipLength - 1)] + "…";
        }

        return new TrayView(
            state,
            tooltip,
            stateText + " · " + lastSync,
            detail,
            folders,
            CanPause: status.Paired,
            status.Paused,
            status.Paired,
            status.ServerUrl);
    }

    public static TrayState ComputeState(AgentStatusSnapshot status)
    {
        ArgumentNullException.ThrowIfNull(status);
        if (!status.Paired || status.Connection.State == ConnectionState.PairingRequired)
        {
            return TrayState.PairingRequired;
        }

        if (status.Paused)
        {
            return TrayState.Paused;
        }

        if (status.Connection.State == ConnectionState.UpdateRequired
            || status.SettingsError is not null
            || status.Shares.Any(s => s.IndexState is ShareIndexState.Failed))
        {
            return TrayState.Error;
        }

        if (status.Connection.State != ConnectionState.Connected)
        {
            return TrayState.Offline;
        }

        return status.PendingHashes > 0 || status.Shares.Any(s => s.IndexState is ShareIndexState.Scanning)
            ? TrayState.Syncing
            : TrayState.Connected;
    }

    /// <summary>Why the last connection ended, for the tray; null when there is nothing to say.</summary>
    public static string? OfflineReason(string? lastError)
    {
        if (string.IsNullOrWhiteSpace(lastError))
        {
            return null;
        }

        // Close reason of the server's TLS check (reverse proxy not trusted).
        return lastError.Contains("TLS required", StringComparison.OrdinalIgnoreCase)
            ? Strings.Get(K.ReasonTlsRequired)
            : Strings.Format(K.StatusOfflineReason, lastError.Trim());
    }

    /// <summary>Localized server state of a share for the folder list.</summary>
    public static string ShareStateText(ShareStatus share, ConnectionState connection = ConnectionState.Connected)
    {
        ArgumentNullException.ThrowIfNull(share);
        if (share.IndexState == ShareIndexState.Unavailable)
        {
            return Strings.Get(K.ShareStateUnavailable);
        }

        if (share.ServerState is null && connection != ConnectionState.Connected)
        {
            return Strings.Get(K.ShareStateNotConnected);
        }

        return share.ServerState switch
        {
            ShareState.Enabled => Strings.Get(K.ShareStateEnabled),
            ShareState.Pending => Strings.Get(K.ShareStatePending),
            ShareState.Disabled => Strings.Get(K.ShareStateDisabled),
            _ => Strings.Get(K.ShareStateUnknown),
        };
    }
}
