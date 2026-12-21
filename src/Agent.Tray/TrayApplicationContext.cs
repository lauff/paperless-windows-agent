using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using PaperlessAgent.Core;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.Core.Updates;
using PaperlessAgent.Host.Platform;
using PaperlessAgent.Host.Presentation;
using K = PaperlessAgent.Host.Presentation.Strings.Keys;

namespace PaperlessAgent.Tray;

/// <summary>
/// The notification area icon, its menu and toasts. No window appears at logon; dialogs open
/// only from the menu. Talks to the engine only through <see cref="IAgentStatus"/> and
/// <see cref="IAgentControl"/> (ADR 0001).
/// </summary>
internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly IAgentStatus _status;
    private readonly IAgentControl _control;
    private readonly AgentPaths _paths;
    private readonly NotifyIcon _icon;
    private readonly TrayIcons _icons = new();
    private readonly NotificationPolicy _notifications = new();
    private readonly SynchronizationContext _ui;
    private readonly ILogger _logger;
    private volatile bool _exitRequested;
    private static readonly TimeSpan ExitDeadline = TimeSpan.FromSeconds(12);
    private readonly System.Windows.Forms.Timer _refresh;
    private readonly RunKeyAutostart _autostart = new();
    private readonly EventWaitHandle _showEvent;
    private readonly RegisteredWaitHandle _showRegistration;
    private readonly EventWaitHandle _exitEvent;
    private readonly RegisteredWaitHandle _exitRegistration;
    private readonly ToolStripMenuItem _statusItem = new() { Enabled = false };
    private readonly ToolStripMenuItem _detailItem = new() { Enabled = false };
    private readonly ToolStripMenuItem _foldersItem = new() { Enabled = false };
    private readonly ToolStripMenuItem _pauseItem = new();
    private readonly ToolStripMenuItem _openItem = new();
    private readonly ToolStripMenuItem _manageItem = new();
    private readonly ToolStripMenuItem _pairItem = new();
    private readonly ToolStripMenuItem _unpairItem = new();
    private readonly ToolStripMenuItem _autostartItem = new() { CheckOnClick = false };
    private readonly ToolStripMenuItem _autoUpdateItem = new() { CheckOnClick = false };
    private readonly ToolStripMenuItem _checkUpdatesItem = new();
    private readonly ToolStripMenuItem _downloadUpdateItem = new();
    private readonly ToolStripMenuItem _logItem = new();
    private readonly ToolStripMenuItem _diagnosticsItem = new();
    private readonly ToolStripMenuItem _aboutItem = new();
    private readonly ToolStripMenuItem _quitItem = new();
    private FoldersDialog? _folders;
    private PairingDialog? _pairing;
    private TrayView? _view;

    public TrayApplicationContext(IAgentStatus status, IAgentControl control, AgentPaths paths, bool showWelcome, ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _status = status;
        _control = control;
        _paths = paths;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        _pauseItem.Click += async (_, _) => await _control.SetPausedAsync(!(_view?.Paused ?? false));
        _openItem.Click += (_, _) => OpenPaperless();
        _manageItem.Click += (_, _) => ShowFolders();
        _pairItem.Click += (_, _) => ShowPairing();
        _unpairItem.Click += async (_, _) => await UnpairAsync();
        _autostartItem.Click += (_, _) => ToggleAutostart();
        _autoUpdateItem.Click += async (_, _) => await _control.SetAutoUpdateAsync(!_status.GetStatus().AutoUpdate);
        _checkUpdatesItem.Click += (_, _) =>
        {
            _notifications.UpdateCheckRequested();
            _control.CheckForUpdates();
        };
        _downloadUpdateItem.Click += (_, _) => OpenUrl(ReleasesUrl);
        _logItem.Click += (_, _) => OpenFolder(_paths.LogDirectory);
        _diagnosticsItem.Click += async (_, _) => await ExportDiagnosticsAsync();
        _aboutItem.Click += (_, _) => MessageBox.Show(
            Strings.Format(K.AboutText, AgentInfo.Version, AgentInfo.Subprotocol),
            Strings.Get(K.MenuAbout),
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
        _quitItem.Click += (_, _) => ExitThread();

        var menu = new ContextMenuStrip();
        menu.Items.AddRange(
        [
            _statusItem, _detailItem, _foldersItem, new ToolStripSeparator(),
            _pauseItem, _openItem, _manageItem, new ToolStripSeparator(),
            _pairItem, _unpairItem, _autostartItem, _logItem, _diagnosticsItem, new ToolStripSeparator(),
            _downloadUpdateItem, _checkUpdatesItem, _autoUpdateItem, new ToolStripSeparator(),
            _aboutItem, _quitItem,
        ]);
        menu.Opening += (_, _) => Render();

        _icon = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                ShowFolders();
            }
        };

        _status.StatusChanged += OnStatusChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        // Second instance asks us to show the folder window.
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceSignals.ShowEventName);
        _showRegistration = ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) => _ui.Post(_ => ShowFolders(), null), null, Timeout.Infinite, executeOnlyOnce: false);

        // Installer or updater asks us to quit (PaperlessAgent.exe --exit).
        _exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceSignals.ExitEventName);
        _exitRegistration = ThreadPool.RegisterWaitForSingleObject(_exitEvent, (_, _) => OnExitRequested(), null, Timeout.Infinite, executeOnlyOnce: true);

        // Last contact / next attempt texts age; refresh every 30 s.
        _refresh = new System.Windows.Forms.Timer { Interval = 30_000 };
        _refresh.Tick += (_, _) => Render();
        _refresh.Start();

        if (_autostart.IsEnabled)
        {
            // Keep the Run entry pointing at the current executable (after updates).
            _autostart.Enable(Application.ExecutablePath);
        }

        Render();
        if (VersionMarker.RecordAndGetPrevious(Path.Combine(_paths.DataDirectory, "last-version.txt"), AgentInfo.Version) is not null)
        {
            _icon.ShowBalloonTip(5000, Strings.Get(K.AppName), Strings.Format(K.NotifyUpdated, AgentInfo.Version), ToolTipIcon.Info);
        }

        if (showWelcome && !_status.GetStatus().Paired)
        {
            ShowPairing();
        }
    }

    private void OnStatusChanged() => _ui.Post(_ => Render(), null);

    /// <summary>
    /// An exit was requested. Set before the request is posted to the UI thread: a request that
    /// arrives while the app is still starting can be handled before <c>Application.Run</c>
    /// listens for <see cref="ApplicationContext.ExitThread"/>, so Program checks this flag.
    /// </summary>
    public bool ExitRequested => _exitRequested;

    private void OnExitRequested()
    {
        TrayLog.ExitRequested(_logger);
        _exitRequested = true;

        // Last resort: the installer waits 20 s and then replaces files of a running program.
        // If the normal shutdown has not ended the process by then, end it.
        _ = Task.Delay(ExitDeadline).ContinueWith(
            _ =>
            {
                TrayLog.ExitForced(_logger);
                Environment.Exit(0);
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
        try
        {
            _ui.Post(_ => ExitThread(), null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // The UI thread cannot take messages: quit without it, the installer is waiting.
            TrayLog.ExitRequestFailed(_logger, ex);
            Environment.Exit(0);
        }
    }

    private void Render()
    {
        var snapshot = _status.GetStatus();
        var now = DateTimeOffset.UtcNow;
        var view = TrayPresenter.Present(snapshot, now);
        _view = view;

        _icon.Icon = _icons.Get(view.State);
        _icon.Text = view.Tooltip;
        _statusItem.Text = view.StatusLine;
        _detailItem.Text = view.DetailLine;
        _foldersItem.Text = view.FoldersLine;
        _pauseItem.Text = Strings.Get(view.Paused ? K.MenuResume : K.MenuPause);
        _pauseItem.Enabled = view.CanPause;
        _openItem.Text = Strings.Get(K.MenuOpenPaperless);
        _openItem.Enabled = view.PaperlessUrl is not null;
        _manageItem.Text = Strings.Get(K.MenuManageFolders);
        _pairItem.Text = Strings.Get(K.MenuPair);
        _pairItem.Visible = !view.Paired;
        _unpairItem.Text = Strings.Get(K.MenuUnpair);
        _unpairItem.Visible = view.Paired;
        _autostartItem.Text = Strings.Get(K.MenuAutostart);
        _autostartItem.Checked = _autostart.IsEnabled;
        _logItem.Text = Strings.Get(K.MenuOpenLogFolder);
        _autoUpdateItem.Text = Strings.Get(K.MenuAutoUpdate);
        _autoUpdateItem.Checked = snapshot.AutoUpdate;
        _checkUpdatesItem.Text = Strings.Get(K.MenuCheckUpdates);
        _downloadUpdateItem.Visible = snapshot.Update is { Phase: UpdatePhase.Available or UpdatePhase.Failed, Version: not null };
        _downloadUpdateItem.Text = Strings.Format(K.MenuDownloadUpdate, snapshot.Update?.Version ?? string.Empty);
        _diagnosticsItem.Text = Strings.Get(K.MenuExportDiagnostics);
        _aboutItem.Text = Strings.Get(K.MenuAbout);
        _quitItem.Text = Strings.Get(K.MenuQuit);

        foreach (var note in _notifications.Evaluate(snapshot, now))
        {
            _icon.ShowBalloonTip(
                5000,
                Strings.Get(K.AppName),
                note.Text,
                note.IsWarning ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }

        _folders?.Refresh(snapshot);
    }

    private void ShowFolders()
    {
        if (_folders is { IsDisposed: false })
        {
            _folders.Activate();
            return;
        }

        _folders = new FoldersDialog(_status, _control);
        _folders.FormClosed += (_, _) => _folders = null;
        _folders.Show();
    }

    private void ShowPairing()
    {
        if (_pairing is { IsDisposed: false })
        {
            _pairing.Activate();
            return;
        }

        _pairing = new PairingDialog(_control);
        _pairing.FormClosed += (_, _) => _pairing = null;
        _pairing.Show();
    }

    private async Task UnpairAsync()
    {
        var answer = MessageBox.Show(
            Strings.Get(K.UnpairConfirm),
            Strings.Get(K.MenuUnpair),
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2);
        if (answer == DialogResult.Yes)
        {
            await _control.UnpairAsync();
        }
    }

    private void ToggleAutostart()
    {
        if (_autostart.IsEnabled)
        {
            _autostart.Disable();
        }
        else
        {
            _autostart.Enable(Application.ExecutablePath);
        }

        Render();
    }

    private const string ReleasesUrl = "https://github.com/lauff/paperless-windows-agent/releases/latest";

    private static void OpenUrl(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    private void OpenPaperless()
    {
        if (_view?.PaperlessUrl is { } url && url.Scheme is "https" or "http")
        {
            Process.Start(new ProcessStartInfo(url.ToString()) { UseShellExecute = true });
        }
    }

    private async Task ExportDiagnosticsAsync()
    {
        using var dialog = new SaveFileDialog
        {
            Filter = Strings.Get(K.DiagnosticsFileFilter),
            FileName = $"PaperlessAgent-diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.zip",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            OverwritePrompt = true,
        };
        if (dialog.ShowDialog() != DialogResult.OK)
        {
            return;
        }

        try
        {
            await _control.ExportDiagnosticsAsync(dialog.FileName);
            MessageBox.Show(Strings.Format(K.DiagnosticsExported, dialog.FileName), Strings.Get(K.AppName), MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(Strings.Format(K.DiagnosticsFailed, ex.Message), Strings.Get(K.AppName), MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            _control.NotifyResumed();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _status.StatusChanged -= OnStatusChanged;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _showRegistration.Unregister(null);
            _showEvent.Dispose();
            _exitRegistration.Unregister(null);
            _exitEvent.Dispose();
            _refresh.Dispose();
            _folders?.Dispose();
            _pairing?.Dispose();
            _icon.Visible = false;
            _icon.Dispose();
            _icons.Dispose();
        }

        base.Dispose(disposing);
    }
}
