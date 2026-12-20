using PaperlessAgent.Core.Connection;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.Core.Updates;
using K = PaperlessAgent.Host.Presentation.Strings.Keys;

namespace PaperlessAgent.Host.Presentation;

/// <summary>A notification to show as a Windows toast.</summary>
public sealed record TrayNotification(string Text, bool IsWarning);

/// <summary>
/// Decides which events deserve a toast. Only important ones: pairing done, connection lost for
/// a long time, update required, pairing lost, settings reset. Each is shown once per episode.
/// </summary>
public sealed class NotificationPolicy
{
    private readonly TimeSpan _offlineThreshold;
    private bool? _lastPaired;
    private bool _pairedNoticePending;
    private DateTimeOffset? _offlineSince;
    private bool _offlineNotified;
    private bool _updateNotified;
    private bool _settingsNotified;
    private string? _updateToastKey;
    private bool _manualCheck;

    public NotificationPolicy(TimeSpan? offlineThreshold = null) =>
        _offlineThreshold = offlineThreshold ?? TimeSpan.FromMinutes(30);

    public IReadOnlyList<TrayNotification> Evaluate(AgentStatusSnapshot status, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(status);
        var result = new List<TrayNotification>();

        if (status.SettingsError is { } error && !_settingsNotified)
        {
            _settingsNotified = true;
            result.Add(new TrayNotification(Strings.Format(K.NotifySettingsError, error), true));
        }

        // Only a pairing that happens while running is worth a toast; it is shown once connected.
        if (_lastPaired == false && status.Paired)
        {
            _pairedNoticePending = true;
        }

        if (_pairedNoticePending && status.Paired && status.Connection.State == ConnectionState.Connected)
        {
            _pairedNoticePending = false;
            result.Add(new TrayNotification(Strings.Get(K.NotifyPaired), false));
        }

        if (_lastPaired == true && !status.Paired)
        {
            _pairedNoticePending = false;
            result.Add(new TrayNotification(Strings.Get(K.NotifyPairingRequired), true));
        }

        _lastPaired = status.Paired;

        if (status.Connection.State == ConnectionState.UpdateRequired)
        {
            if (!_updateNotified)
            {
                _updateNotified = true;
                result.Add(new TrayNotification(Strings.Get(K.NotifyUpdateRequired), true));
            }
        }
        else
        {
            _updateNotified = false;
        }

        if (status.Update is { } update && UpdateNotification(update) is { } updateNote)
        {
            result.Add(updateNote);
        }

        var offline = status.Paired && !status.Paused
            && status.Connection.State is ConnectionState.Offline or ConnectionState.Connecting;
        if (offline)
        {
            _offlineSince ??= now;
            if (!_offlineNotified && now - _offlineSince.Value >= _offlineThreshold)
            {
                _offlineNotified = true;
                result.Add(new TrayNotification(Strings.Format(K.NotifyOfflineLong, (int)(now - _offlineSince.Value).TotalMinutes), true));
            }
        }
        else if (status.Connection.State == ConnectionState.Connected)
        {
            _offlineSince = null;
            _offlineNotified = false;
        }

        return result;
    }

    /// <summary>The user asked for a check: its result is shown even when there is no update.</summary>
    public void UpdateCheckRequested() => _manualCheck = true;

    /// <summary>One toast per update version and phase; "up to date" only after a manual check.</summary>
    private TrayNotification? UpdateNotification(UpdateState update)
    {
        TrayNotification? note = update.Phase switch
        {
            UpdatePhase.Available => new(Strings.Format(K.NotifyUpdateAvailable, update.Version), false),
            UpdatePhase.Installing => new(Strings.Format(K.NotifyUpdateInstalling, update.Version), false),
            UpdatePhase.Failed => new(Strings.Format(K.NotifyUpdateFailed, update.Version ?? "?", update.Error), true),
            UpdatePhase.UpToDate when _manualCheck => new(Strings.Format(K.NotifyUpToDate, Core.AgentInfo.Version), false),
            _ => null,
        };
        if (update.Phase is UpdatePhase.UpToDate or UpdatePhase.Available or UpdatePhase.Failed or UpdatePhase.Installing)
        {
            if (note is not null && _manualCheck)
            {
                _manualCheck = false;
                _updateToastKey = $"{update.Phase}:{update.Version}";
                return note;
            }

            var key = $"{update.Phase}:{update.Version}";
            if (note is null || key == _updateToastKey)
            {
                return null;
            }

            _updateToastKey = key;
            return note;
        }

        return null;
    }
}
