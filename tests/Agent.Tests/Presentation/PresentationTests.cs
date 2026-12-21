using System.Globalization;
using System.Resources;
using PaperlessAgent.Core.Connection;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.Core.Indexing;
using PaperlessAgent.Core.Platform;
using PaperlessAgent.Core.Updates;
using PaperlessAgent.Host.Presentation;
using PaperlessAgent.Tests.Support;
using K = PaperlessAgent.Host.Presentation.Strings.Keys;

namespace PaperlessAgent.Tests.Presentation;

[Collection(nameof(StringsCultureGroup))]
public sealed class StringsTests
{
    [Fact]
    public void EveryKeyHasEnglishAndGermanText()
    {
        var resources = new ResourceManager("PaperlessAgent.Host.Presentation.Strings", typeof(Strings).Assembly);
        var german = new CultureInfo("de-DE");
        foreach (var key in Strings.AllKeys)
        {
            var en = resources.GetString(key, CultureInfo.InvariantCulture);
            var de = resources.GetString(key, german);
            Assert.False(string.IsNullOrWhiteSpace(en), $"English text missing for {key}");
            Assert.False(string.IsNullOrWhiteSpace(de), $"German text missing for {key}");
            Assert.Equal(CountPlaceholders(en!), CountPlaceholders(de!));
        }
    }

    [Fact]
    public void PaperlessIsAlwaysCapitalizedInTheUi()
    {
        var resources = new ResourceManager("PaperlessAgent.Host.Presentation.Strings", typeof(Strings).Assembly);
        foreach (var culture in new[] { CultureInfo.InvariantCulture, new CultureInfo("de-DE") })
        {
            foreach (var key in Strings.AllKeys)
            {
                var text = resources.GetString(key, culture)!;
                Assert.DoesNotMatch(@"\bpaperless\b", text);
            }
        }
    }

    [Fact]
    public void GermanIsUsedForGermanCulture()
    {
        Strings.Culture = new CultureInfo("de-DE");
        try
        {
            Assert.Equal("Pausieren", Strings.Get(K.MenuPause));
            Assert.Equal("Kopplung erforderlich", Strings.Get(K.StatePairingRequired));
        }
        finally
        {
            Strings.Culture = null;
        }
    }

    [Fact]
    public void EnglishIsTheFallback()
    {
        Strings.Culture = new CultureInfo("fr-FR");
        try
        {
            Assert.Equal("Pause", Strings.Get(K.MenuPause));
        }
        finally
        {
            Strings.Culture = null;
        }
    }

    [Fact]
    public void MissingKeyThrows() => Assert.Throws<KeyNotFoundException>(() => Strings.Get("DoesNotExist"));

    private static int CountPlaceholders(string text) =>
        Enumerable.Range(0, 5).Count(i => text.Contains("{" + i + "}", StringComparison.Ordinal));
}

[CollectionDefinition(nameof(StringsCultureGroup), DisableParallelization = true)]
public sealed class StringsCultureGroup;

[Collection(nameof(StringsCultureGroup))]
public sealed class TrayPresenterTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    public TrayPresenterTests() => Strings.Culture = new CultureInfo("de-DE");

    public void Dispose() => Strings.Culture = null;

    private static AgentStatusSnapshot Status(
        ConnectionState state = ConnectionState.Connected,
        bool paused = false,
        bool paired = true,
        int pending = 0,
        string? settingsError = null,
        ShareIndexState? indexState = ShareIndexState.Ready,
        DateTimeOffset? next = null,
        string? lastError = null) => new(
        new ConnectionStatus(state, Now, lastError, next),
        paused,
        paired,
        pending,
        [new ShareStatus("s-1", "Dokumente", @"D:\Dokumente", "enabled", indexState, 42)],
        new Uri("https://paperless.example.com/"),
        settingsError,
        Now.AddMinutes(-1));

    [Theory]
    [InlineData(ConnectionState.Connected, false, true, 0, TrayState.Connected)]
    [InlineData(ConnectionState.Connected, false, true, 5, TrayState.Syncing)]
    [InlineData(ConnectionState.Connected, true, true, 0, TrayState.Paused)]
    [InlineData(ConnectionState.Offline, true, true, 0, TrayState.Paused)]
    [InlineData(ConnectionState.Offline, false, true, 0, TrayState.Offline)]
    [InlineData(ConnectionState.Connecting, false, true, 0, TrayState.Offline)]
    [InlineData(ConnectionState.UpdateRequired, false, true, 0, TrayState.Error)]
    [InlineData(ConnectionState.PairingRequired, false, true, 0, TrayState.PairingRequired)]
    [InlineData(ConnectionState.Connected, false, false, 0, TrayState.PairingRequired)]
    public void MapsStates(ConnectionState connection, bool paused, bool paired, int pending, TrayState expected) =>
        Assert.Equal(expected, TrayPresenter.ComputeState(Status(connection, paused, paired, pending)));

    [Fact]
    public void ScanningShareIsSyncingAndFailedShareIsError()
    {
        Assert.Equal(TrayState.Syncing, TrayPresenter.ComputeState(Status(indexState: ShareIndexState.Scanning)));
        Assert.Equal(TrayState.Error, TrayPresenter.ComputeState(Status(indexState: ShareIndexState.Failed)));
        Assert.Equal(TrayState.Error, TrayPresenter.ComputeState(Status(settingsError: "broken")));
    }

    [Fact]
    public void ViewTextsAreGerman()
    {
        var view = TrayPresenter.Present(Status(pending: 120), Now);

        Assert.StartsWith("Paperless-Agent: Synchronisiert", view.Tooltip, StringComparison.Ordinal);
        Assert.Equal("120 Dateien warten auf Prüfsummen", view.DetailLine);
        Assert.Equal("1 Ordner, 42 Dateien", view.FoldersLine);
        Assert.StartsWith("Synchronisiert · Letzter Kontakt:", view.StatusLine, StringComparison.Ordinal);
        Assert.True(view.CanPause);
        Assert.Equal(new Uri("https://paperless.example.com/"), view.PaperlessUrl);
    }

    [Fact]
    public void OfflineShowsNextAttempt()
    {
        var view = TrayPresenter.Present(Status(ConnectionState.Offline, next: Now.AddMinutes(2)), Now);
        Assert.StartsWith("Nächster Versuch:", view.DetailLine, StringComparison.Ordinal);
        Assert.Contains("Offline", view.Tooltip, StringComparison.Ordinal);
    }

    [Fact]
    public void UpdateRequiredText() =>
        Assert.Contains("Update erforderlich", TrayPresenter.Present(Status(ConnectionState.UpdateRequired), Now).Tooltip, StringComparison.Ordinal);

    [Fact]
    public void TooltipNeverExceedsWindowsLimit()
    {
        Strings.Culture = CultureInfo.InvariantCulture;
        var view = TrayPresenter.Present(Status(pending: int.MaxValue), Now);
        Assert.True(view.Tooltip.Length <= TrayPresenter.MaxTooltipLength);
    }

    [Theory]
    [InlineData("enabled", ShareIndexState.Ready, "Aktiviert")]
    [InlineData("pending", ShareIndexState.Ready, "Wartet auf Freigabe in Paperless")]
    [InlineData("disabled", ShareIndexState.Ready, "In Paperless deaktiviert")]
    [InlineData(null, ShareIndexState.Ready, "Noch nicht gemeldet")]
    [InlineData("enabled", ShareIndexState.Unavailable, "Ordner nicht erreichbar")]
    public void ShareStateTexts(string? server, ShareIndexState index, string expected) =>
        Assert.Equal(expected, TrayPresenter.ShareStateText(new ShareStatus("s", "n", "p", server, index, 0)));

    [Theory]
    [InlineData(ConnectionState.Offline, "Nicht verbunden")]
    [InlineData(ConnectionState.Connecting, "Nicht verbunden")]
    [InlineData(ConnectionState.Connected, "Noch nicht gemeldet")]
    public void ShareWithoutServerStateSaysWhetherTheAgentIsConnected(ConnectionState connection, string expected) =>
        Assert.Equal(expected, TrayPresenter.ShareStateText(new ShareStatus("s", "n", "p", null, ShareIndexState.Ready, 0), connection));

    [Fact]
    public void OfflineDetailShowsTheReason()
    {
        var view = TrayPresenter.Present(Status(ConnectionState.Offline, next: Now.AddMinutes(1), lastError: "TLS required"), Now);

        Assert.StartsWith("Paperless lehnt die Verbindung als unverschlüsselt ab.", view.DetailLine, StringComparison.Ordinal);
        Assert.Contains("Nächster Versuch", view.DetailLine, StringComparison.Ordinal);
    }

    [Fact]
    public void OfflineReasons()
    {
        Assert.Null(TrayPresenter.OfflineReason(null));
        Assert.Null(TrayPresenter.OfflineReason(" "));
        Assert.Contains("PAPERLESS_TRUSTED_PROXIES", TrayPresenter.OfflineReason("TLS required"), StringComparison.Ordinal);
        Assert.Equal("Getrennt: Connection refused", TrayPresenter.OfflineReason("Connection refused "));
    }
}

[Collection(nameof(StringsCultureGroup))]
public sealed class NotificationPolicyTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    public NotificationPolicyTests() => Strings.Culture = new CultureInfo("de-DE");

    public void Dispose() => Strings.Culture = null;

    private static AgentStatusSnapshot U(UpdatePhase phase, string? version = "9.9.9", string? error = null) =>
        new(new ConnectionStatus(ConnectionState.Connected), false, true, 0, [], null, null, null, new UpdateState(phase, version, error));

    [Fact]
    public void UpdateToastsAppearOncePerVersionAndPhase()
    {
        var policy = new NotificationPolicy();
        Assert.Empty(policy.Evaluate(U(UpdatePhase.Checking, null), T0));
        Assert.Empty(policy.Evaluate(U(UpdatePhase.UpToDate, null), T0));

        var available = Assert.Single(policy.Evaluate(U(UpdatePhase.Available), T0));
        Assert.Equal("Paperless Agent 9.9.9 ist verfügbar.", available.Text);
        Assert.False(available.IsWarning);
        Assert.Empty(policy.Evaluate(U(UpdatePhase.Available), T0));
        Assert.Empty(policy.Evaluate(U(UpdatePhase.Checking, "9.9.9"), T0));
        Assert.Empty(policy.Evaluate(U(UpdatePhase.Available), T0));

        Assert.Single(policy.Evaluate(U(UpdatePhase.Available, "10.0.0"), T0));

        var failed = Assert.Single(policy.Evaluate(U(UpdatePhase.Failed, "10.0.0", "SHA-256 does not match"), T0));
        Assert.True(failed.IsWarning);
        Assert.Equal("Update auf 10.0.0 fehlgeschlagen: SHA-256 does not match", failed.Text);

        Assert.Empty(policy.Evaluate(U(UpdatePhase.Downloading, "10.0.1"), T0));
        Assert.Empty(policy.Evaluate(U(UpdatePhase.WaitingForIdle, "10.0.1"), T0));
        var installing = Assert.Single(policy.Evaluate(U(UpdatePhase.Installing, "10.0.1"), T0));
        Assert.Contains("10.0.1", installing.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void UpToDateIsShownOnlyAfterAManualCheck()
    {
        var policy = new NotificationPolicy();
        Assert.Empty(policy.Evaluate(U(UpdatePhase.UpToDate, null), T0));

        policy.UpdateCheckRequested();
        Assert.Empty(policy.Evaluate(U(UpdatePhase.Checking, null), T0));
        var note = Assert.Single(policy.Evaluate(U(UpdatePhase.UpToDate, null), T0));
        Assert.StartsWith("Paperless Agent ", note.Text, StringComparison.Ordinal);
        Assert.EndsWith(" ist aktuell.", note.Text, StringComparison.Ordinal);
        Assert.Empty(policy.Evaluate(U(UpdatePhase.UpToDate, null), T0));

        // A manual check repeats an announcement the user already saw.
        Assert.Single(policy.Evaluate(U(UpdatePhase.Available), T0));
        Assert.Empty(policy.Evaluate(U(UpdatePhase.Available), T0));
        policy.UpdateCheckRequested();
        Assert.Single(policy.Evaluate(U(UpdatePhase.Available), T0));
    }

    private static AgentStatusSnapshot S(ConnectionState state, bool paired = true, bool paused = false, string? settingsError = null) =>
        new(new ConnectionStatus(state), paused, paired, 0, [], null, settingsError, null);

    [Fact]
    public void PairingDuringRuntimeIsAnnouncedOnce()
    {
        var policy = new NotificationPolicy();
        Assert.Empty(policy.Evaluate(S(ConnectionState.PairingRequired, paired: false), T0));
        Assert.Empty(policy.Evaluate(S(ConnectionState.Connecting, paired: true), T0));

        var notes = policy.Evaluate(S(ConnectionState.Connected), T0);
        Assert.Equal("Mit Paperless gekoppelt. Füge Ordner hinzu, um sie freizugeben.", Assert.Single(notes).Text);
        Assert.Empty(policy.Evaluate(S(ConnectionState.Connected), T0));
    }

    [Fact]
    public void StartingAlreadyPairedIsSilent()
    {
        var policy = new NotificationPolicy();
        Assert.Empty(policy.Evaluate(S(ConnectionState.Connecting), T0));
        Assert.Empty(policy.Evaluate(S(ConnectionState.Connected), T0));
    }

    [Fact]
    public void LongOfflineIsAnnouncedOncePerEpisode()
    {
        var policy = new NotificationPolicy(TimeSpan.FromMinutes(30));
        policy.Evaluate(S(ConnectionState.Connected), T0);

        Assert.Empty(policy.Evaluate(S(ConnectionState.Offline), T0));
        Assert.Empty(policy.Evaluate(S(ConnectionState.Offline), T0.AddMinutes(29)));
        var note = Assert.Single(policy.Evaluate(S(ConnectionState.Offline), T0.AddMinutes(31)));
        Assert.Equal("Seit 31 Minuten keine Verbindung zu Paperless.", note.Text);
        Assert.True(note.IsWarning);
        Assert.Empty(policy.Evaluate(S(ConnectionState.Offline), T0.AddMinutes(90)));

        policy.Evaluate(S(ConnectionState.Connected), T0.AddMinutes(91));
        Assert.Empty(policy.Evaluate(S(ConnectionState.Offline), T0.AddMinutes(92)));
        Assert.Single(policy.Evaluate(S(ConnectionState.Offline), T0.AddMinutes(123)));
    }

    [Fact]
    public void PausedIsNeverOffline()
    {
        var policy = new NotificationPolicy(TimeSpan.FromMinutes(1));
        policy.Evaluate(S(ConnectionState.Offline, paused: true), T0);
        Assert.Empty(policy.Evaluate(S(ConnectionState.Offline, paused: true), T0.AddHours(5)));
    }

    [Fact]
    public void UpdateRequiredAndLostPairingAndSettingsErrorAreAnnounced()
    {
        var policy = new NotificationPolicy();
        Assert.Contains(policy.Evaluate(S(ConnectionState.Connected, settingsError: "kaputt"), T0), n => n.Text.Contains("kaputt", StringComparison.Ordinal));
        Assert.Single(policy.Evaluate(S(ConnectionState.UpdateRequired), T0));
        Assert.Empty(policy.Evaluate(S(ConnectionState.UpdateRequired), T0));
        policy.Evaluate(S(ConnectionState.Connected), T0);
        Assert.Contains(policy.Evaluate(S(ConnectionState.PairingRequired, paired: false), T0), n => n.Text.StartsWith("Der Agent ist nicht mehr gekoppelt", StringComparison.Ordinal));
    }
}

[Collection(nameof(StringsCultureGroup))]
public sealed class FolderWarningsTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public FolderWarningsTests() => Strings.Culture = new CultureInfo("de-DE");

    public void Dispose()
    {
        Strings.Culture = null;
        _dir.Dispose();
    }

    private sealed class FakeIdentity(bool stable, string fs) : IFileIdentityProvider
    {
        public string? GetFileId(string fullPath) => null;

        public string? GetFileSystem(string path) => fs;

        public bool HasStableIds(string path) => stable;
    }

    [Fact]
    public void PlainLocalFolderHasNoWarnings()
    {
        var warnings = FolderWarnings.Analyze(_dir.Path, [], new FakeIdentity(true, "NTFS"), _ => null, _ => false);
        Assert.Empty(warnings);
    }

    [Fact]
    public void WarnsForOneDriveFolders()
    {
        var oneDrive = _dir.Combine("OneDrive - Firma");
        var docs = Path.Combine(oneDrive, "Dokumente");
        Directory.CreateDirectory(docs);

        var warnings = FolderWarnings.Analyze(docs, [], new FakeIdentity(true, "NTFS"), v => v == "OneDriveCommercial" ? oneDrive : null, _ => false);

        var w = Assert.Single(warnings);
        Assert.Equal(FolderWarningKind.CloudSynced, w.Kind);
        Assert.Contains("OneDrive", w.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void WarnsForNetworkDrivesWithoutStableIds()
    {
        var warnings = FolderWarnings.Analyze(_dir.Path, [], new FakeIdentity(false, "exFAT"), _ => null, _ => true);

        Assert.Contains(warnings, w => w.Kind == FolderWarningKind.NetworkDrive);
        Assert.Contains(warnings, w => w.Kind == FolderWarningKind.NoStableIds && w.Text.Contains("exFAT", StringComparison.Ordinal));
    }

    [Fact]
    public void WarnsForMissingAndOverlappingFolders()
    {
        var missing = FolderWarnings.Analyze(_dir.Combine("nope"), [], new FakeIdentity(true, "NTFS"), _ => null, _ => false);
        Assert.Equal(FolderWarningKind.NotFound, Assert.Single(missing).Kind);

        var sub = _dir.Combine("sub");
        Directory.CreateDirectory(sub);
        var overlap = FolderWarnings.Analyze(sub, [_dir.Path], new FakeIdentity(true, "NTFS"), _ => null, _ => false);
        Assert.Equal(FolderWarningKind.Overlap, Assert.Single(overlap).Kind);
    }

    [Theory]
    [InlineData(@"\\nas\share", true)]
    [InlineData("/home/user", false)]
    public void UncPathsAreNetworkDrives(string path, bool expected) =>
        Assert.Equal(expected, FolderWarnings.IsNetworkDrive(path));
}

public sealed class AutostartTests
{
    [WindowsFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void RunKeyAutostartRoundTrip()
    {
        var key = @"Software\PaperlessAgentTests\Run-" + Guid.NewGuid().ToString("N");
        var autostart = new Host.Platform.RunKeyAutostart(key);
        try
        {
            Assert.False(autostart.IsEnabled);
            autostart.Enable(@"C:\Program Files\Paperless Agent\PaperlessAgent.exe");
            Assert.True(autostart.IsEnabled);
            Assert.Equal("\"C:\\Program Files\\Paperless Agent\\PaperlessAgent.exe\" --background", autostart.Command);
            autostart.Disable();
            autostart.Disable();
            Assert.False(autostart.IsEnabled);
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\PaperlessAgentTests", throwOnMissingSubKey: false);
        }
    }
}
