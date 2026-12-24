using System.Globalization;
using System.Resources;

namespace PaperlessAgent.Host.Presentation;

/// <summary>
/// Localized UI strings. English source strings in <c>Strings.resx</c>, German in
/// <c>Strings.de.resx</c>. Never hard-code UI text; add a key here and to both files.
/// </summary>
public static class Strings
{
    private static readonly ResourceManager Resources =
        new("PaperlessAgent.Host.Presentation.Strings", typeof(Strings).Assembly);

    /// <summary>Culture for UI texts; null = current UI culture.</summary>
    public static CultureInfo? Culture { get; set; }

    public static string Get(string key) =>
        Resources.GetString(key, Culture) ?? throw new KeyNotFoundException($"Missing UI string '{key}'.");

    public static string Format(string key, params object?[] args) =>
        string.Format(Culture ?? CultureInfo.CurrentCulture, Get(key), args);

    /// <summary>All keys (used by tests to check both languages are complete).</summary>
    public static IReadOnlyList<string> AllKeys { get; } = typeof(Keys)
        .GetFields()
        .Select(f => (string)f.GetValue(null)!)
        .ToList();

#pragma warning disable CA1034 // Nested constants keep call sites short: Strings.Keys.MenuPause.
    public static class Keys
    {
        public const string AppName = nameof(AppName);

        public const string StateConnected = nameof(StateConnected);

        public const string StateSyncing = nameof(StateSyncing);

        public const string StatePaused = nameof(StatePaused);

        public const string StateOffline = nameof(StateOffline);

        public const string StateConnecting = nameof(StateConnecting);

        public const string StateError = nameof(StateError);

        public const string StatePairingRequired = nameof(StatePairingRequired);

        public const string StateUpdateRequired = nameof(StateUpdateRequired);

        public const string StatusHashesPending = nameof(StatusHashesPending);

        public const string StatusAllHashed = nameof(StatusAllHashed);

        public const string StatusLastSync = nameof(StatusLastSync);

        public const string StatusNeverSynced = nameof(StatusNeverSynced);

        public const string StatusNextAttempt = nameof(StatusNextAttempt);

        public const string StatusOfflineReason = nameof(StatusOfflineReason);

        public const string ReasonTlsRequired = nameof(ReasonTlsRequired);

        public const string ShareStateNotConnected = nameof(ShareStateNotConnected);

        public const string StatusFolders = nameof(StatusFolders);

        public const string MenuPause = nameof(MenuPause);

        public const string MenuResume = nameof(MenuResume);

        public const string MenuOpenPaperless = nameof(MenuOpenPaperless);

        public const string MenuManageFolders = nameof(MenuManageFolders);

        public const string MenuPair = nameof(MenuPair);

        public const string MenuUnpair = nameof(MenuUnpair);

        public const string MenuOpenLogFolder = nameof(MenuOpenLogFolder);

        public const string MenuExportDiagnostics = nameof(MenuExportDiagnostics);

        public const string DiagnosticsExported = nameof(DiagnosticsExported);

        public const string DiagnosticsFailed = nameof(DiagnosticsFailed);

        public const string DiagnosticsFileFilter = nameof(DiagnosticsFileFilter);

        public const string MenuAbout = nameof(MenuAbout);

        public const string MenuQuit = nameof(MenuQuit);

        public const string MenuAutostart = nameof(MenuAutostart);

        public const string NotifyPaired = nameof(NotifyPaired);

        public const string NotifyOfflineLong = nameof(NotifyOfflineLong);

        public const string NotifyUpdateRequired = nameof(NotifyUpdateRequired);

        public const string MenuAutoUpdate = nameof(MenuAutoUpdate);

        public const string MenuCheckUpdates = nameof(MenuCheckUpdates);

        public const string MenuDownloadUpdate = nameof(MenuDownloadUpdate);

        public const string NotifyUpdateAvailable = nameof(NotifyUpdateAvailable);

        public const string NotifyUpdateInstalling = nameof(NotifyUpdateInstalling);

        public const string NotifyUpdateFailed = nameof(NotifyUpdateFailed);

        public const string NotifyUpdated = nameof(NotifyUpdated);

        public const string NotifyUpToDate = nameof(NotifyUpToDate);

        public const string NotifyPairingRequired = nameof(NotifyPairingRequired);

        public const string NotifySettingsError = nameof(NotifySettingsError);

        public const string PairTitle = nameof(PairTitle);

        public const string PairIntro = nameof(PairIntro);

        public const string PairLinkLabel = nameof(PairLinkLabel);

        public const string PairOrSeparately = nameof(PairOrSeparately);

        public const string PairServerLabel = nameof(PairServerLabel);

        public const string PairCodeLabel = nameof(PairCodeLabel);

        public const string PairButton = nameof(PairButton);

        public const string Cancel = nameof(Cancel);

        public const string Close = nameof(Close);

        public const string OK = nameof(OK);

        public const string PairWorking = nameof(PairWorking);

        public const string PairSuccess = nameof(PairSuccess);

        public const string PairInvalidInput = nameof(PairInvalidInput);

        public const string PairInvalidCode = nameof(PairInvalidCode);

        public const string PairRateLimited = nameof(PairRateLimited);

        public const string PairTlsError = nameof(PairTlsError);

        public const string PairUnreachable = nameof(PairUnreachable);

        public const string PairInsecureUrl = nameof(PairInsecureUrl);

        public const string PairServerError = nameof(PairServerError);

        public const string UnpairConfirm = nameof(UnpairConfirm);

        public const string FoldersTitle = nameof(FoldersTitle);

        public const string FoldersIntro = nameof(FoldersIntro);

        public const string FoldersColumnName = nameof(FoldersColumnName);

        public const string FoldersColumnPath = nameof(FoldersColumnPath);

        public const string FoldersColumnState = nameof(FoldersColumnState);

        public const string FoldersColumnFiles = nameof(FoldersColumnFiles);

        public const string FoldersAdd = nameof(FoldersAdd);

        public const string FoldersRemove = nameof(FoldersRemove);

        public const string FoldersRename = nameof(FoldersRename);

        public const string FoldersColumnMode = nameof(FoldersColumnMode);

        public const string FoldersMode = nameof(FoldersMode);

        public const string ModeTitle = nameof(ModeTitle);

        public const string ModeReadOnly = nameof(ModeReadOnly);

        public const string ModeReadOnlyDescription = nameof(ModeReadOnlyDescription);

        public const string ModeUploadOnly = nameof(ModeUploadOnly);

        public const string ModeUploadOnlyDescription = nameof(ModeUploadOnlyDescription);

        public const string ModeMoveRename = nameof(ModeMoveRename);

        public const string ModeMoveRenameDescription = nameof(ModeMoveRenameDescription);

        public const string ModeMoveRenameDelete = nameof(ModeMoveRenameDelete);

        public const string ModeMoveRenameDeleteDescription = nameof(ModeMoveRenameDeleteDescription);

        public const string TrashLabel = nameof(TrashLabel);

        public const string TrashOff = nameof(TrashOff);

        public const string TrashChange = nameof(TrashChange);

        public const string TrashSwitchOff = nameof(TrashSwitchOff);

        public const string TrashPickDescription = nameof(TrashPickDescription);

        public const string TrashOffer = nameof(TrashOffer);

        public const string TrashSwitchOffConfirm = nameof(TrashSwitchOffConfirm);

        public const string TrashInvalid = nameof(TrashInvalid);

        public const string TrashNotWritable = nameof(TrashNotWritable);

        public const string FoldersRemoveConfirm = nameof(FoldersRemoveConfirm);

        public const string FoldersPickDescription = nameof(FoldersPickDescription);

        public const string ShareStateEnabled = nameof(ShareStateEnabled);

        public const string ShareStatePending = nameof(ShareStatePending);

        public const string ShareStateDisabled = nameof(ShareStateDisabled);

        public const string ShareStateUnknown = nameof(ShareStateUnknown);

        public const string ShareStateUnavailable = nameof(ShareStateUnavailable);

        public const string WarningCloudSynced = nameof(WarningCloudSynced);

        public const string WarningNetworkDrive = nameof(WarningNetworkDrive);

        public const string WarningNoStableIds = nameof(WarningNoStableIds);

        public const string WarningNotFound = nameof(WarningNotFound);

        public const string WarningOverlap = nameof(WarningOverlap);

        public const string AboutText = nameof(AboutText);

        public const string Error = nameof(Error);
    }
#pragma warning restore CA1034
}
