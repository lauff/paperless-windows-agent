using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Connection;
using PaperlessAgent.Core.Diagnostics;
using PaperlessAgent.Core.Handlers;
using PaperlessAgent.Core.Indexing;
using PaperlessAgent.Core.Pairing;
using PaperlessAgent.Core.Platform;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.Core.Security;

namespace PaperlessAgent.Core.Engine;

/// <summary>Dependencies of the engine; defaults are the production implementations.</summary>
public sealed record AgentEngineOptions
{
    public required AgentPaths Paths { get; init; }

    public required ITokenProtector TokenProtector { get; init; }

    public IFileIdentityProvider? Identity { get; init; }

    public IPowerStatus? Power { get; init; }

    public ILoggerFactory? LoggerFactory { get; init; }

    public PairingClient? PairingClient { get; init; }

    public Backoff? Backoff { get; init; }

    /// <summary>Use FileSystemWatcher (disable in tests that drive scans manually).</summary>
    public bool Watch { get; init; } = true;

    public string HostName { get; init; } = Environment.MachineName;

    public TimeProvider Time { get; init; } = TimeProvider.System;

    public IDiskSpace? DiskSpace { get; init; }

    public IMeteredNetwork? MeteredNetwork { get; init; }

    public UploadOptions? Uploads { get; init; }

    public IFileOperations? FileOperations { get; init; }

    /// <summary>Auto-update; null disables it (tests, Linux, development).</summary>
    public Updates.UpdateOptions? Updates { get; init; }
}

/// <summary>
/// The background engine: settings, token, index, hashing, request handling and the connection.
/// Hosted in-process by the tray app (ADR 0001); the tray only uses <see cref="IAgentStatus"/>
/// and <see cref="IAgentControl"/>.
/// </summary>
public sealed class AgentEngine : IAgentStatus, IAgentControl, IAgentClientHost, IShareAccess, IUploadShares, IShareModes, ITrashSettings, IAsyncDisposable
{
    private readonly AgentEngineOptions _options;
    private readonly SettingsStore _settingsStore;
    private readonly TokenStore _tokens;
    private readonly IFileIdentityProvider _identity;
    private readonly ILoggerFactory _loggerFactory;
    private readonly PairingClient _pairing;
    private readonly ConcurrentDictionary<string, string> _serverStates = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _settingsLock = new(1, 1);
    private AgentSettings _settings = new();
    private string? _settingsError;
    private IndexDatabase? _database;
    private IndexService? _index;
    private RequestHandler? _handler;
    private FileOperationHandler? _operations;
    private readonly IFileOperations _files;
    private AgentClient? _client;
    private DateTimeOffset? _lastSync;
    private Updates.UpdateService? _updates;
    private ConnectionState _lastConnectionState;

    public AgentEngine(AgentEngineOptions options)
    {
        _options = options;
        _settingsStore = new SettingsStore(options.Paths);
        _tokens = new TokenStore(options.Paths, options.TokenProtector);
        _identity = options.Identity ?? FileIdentityProviders.ForCurrentOs();
        _files = options.FileOperations ?? Platform.FileOperations.ForCurrentOs();
        _loggerFactory = options.LoggerFactory ?? NullLoggerFactory.Instance;
        _pairing = options.PairingClient ?? new PairingClient();
    }

    public event Action? StatusChanged;

    public AgentSettings Settings => _settings;

    public IndexService Index => _index ?? throw new InvalidOperationException("Engine not started.");

    public AgentClient Client => _client ?? throw new InvalidOperationException("Engine not started.");

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        var loaded = _settingsStore.Load();
        _settings = loaded.Settings;
        _settingsError = loaded.Error;

        _options.Paths.EnsureCreated();
        _database = new IndexDatabase(_options.Paths.IndexDatabase);
        var scanOptions = new ScanOptions { SkipCloudPlaceholders = _settings.SkipCloudPlaceholders };
        _index = new IndexService(_database, _identity, scanOptions, _options.Power, _loggerFactory, _options.Watch);
        _index.ChangesAvailable += OnChangesAvailable;
        var metered = _options.MeteredNetwork ?? Platform.MeteredNetwork.ForCurrentOs();
        var limiter = new BandwidthLimiter(() => _settings.EffectiveBytesPerSecond(metered.IsMetered), _options.Time);
        var uploads = new UploadHandler(this, _identity, _options.DiskSpace, _options.Uploads, _loggerFactory.CreateLogger<UploadHandler>(), _options.Time, limiter);
        _operations = new FileOperationHandler(this, _files, uploads.Created, scanOptions, _loggerFactory.CreateLogger<FileOperationHandler>(), this, _identity);
        _handler = new RequestHandler(_database, this, _identity, scanOptions, uploads: uploads, limiter: limiter, operations: _operations) { Paused = _settings.Paused };
        _index.Hasher.Paused = _settings.Paused;
        _client = new AgentClient(this, _handler, _loggerFactory.CreateLogger<AgentClient>(), backoff: _options.Backoff);
        _client.StatusChanged += OnConnectionStatusChanged;
        if (_options.Updates is { } updateOptions)
        {
            _updates = new Updates.UpdateService(
                updateOptions,
                _options.Paths.UpdateDirectory,
                () => _settings.AutoUpdate,
                () => IsIdle,
                _loggerFactory.CreateLogger<Updates.UpdateService>(),
                _options.Time);
            _updates.StateChanged += RaiseStatusChanged;
            _updates.Start();
        }

        await _index.SetSharesAsync(ToIndexed(_settings.Shares), cancellationToken).ConfigureAwait(false);
        _index.Start();
        _client.Start();
        RaiseStatusChanged();
    }

    public async Task StopAsync()
    {
        if (_client is not null)
        {
            await _client.StopAsync().ConfigureAwait(false);
        }
    }

    // ---- IAgentStatus ----------------------------------------------------------------

    public AgentStatusSnapshot GetStatus()
    {
        var settings = _settings;
        var states = _index?.States ?? new Dictionary<string, ShareIndexState>();
        var shares = settings.Shares.Select(s => new ShareStatus(
            s.ShareId,
            s.Name,
            s.Path,
            _serverStates.TryGetValue(s.ShareId, out var server) ? server : null,
            states.TryGetValue(s.ShareId, out var state) ? state : null,
            _database?.CountFiles(s.ShareId) ?? 0,
            s.EffectiveMode,
            _files.HasRecycleBin(s.Path))).ToList();
        return new AgentStatusSnapshot(
            _client?.Status ?? new ConnectionStatus(ConnectionState.Stopped),
            settings.Paused,
            _tokens.HasToken,
            _index?.PendingHashes ?? 0,
            shares,
            settings.ServerUrl,
            _settingsError,
            _lastSync,
            _updates?.State,
            settings.AutoUpdate,
            settings.TrashFolder);
    }

    private void OnConnectionStatusChanged(ConnectionStatus status)
    {
        // The server needs a newer agent: look for an update right away.
        if (status.State == ConnectionState.UpdateRequired && _lastConnectionState != ConnectionState.UpdateRequired)
        {
            _updates?.RequestCheck();
        }

        _lastConnectionState = status.State;
        RaiseStatusChanged();
    }

    // ---- IAgentControl ---------------------------------------------------------------

    public async Task SetPausedAsync(bool paused)
    {
        await UpdateSettingsAsync(s => s with { Paused = paused }).ConfigureAwait(false);
        if (_handler is not null)
        {
            _handler.Paused = paused;
        }

        if (_index is not null)
        {
            _index.Hasher.Paused = paused;
        }

        RaiseStatusChanged();
    }

    public async Task SetSharesAsync(IReadOnlyList<ShareSettings> shares)
    {
        ArgumentNullException.ThrowIfNull(shares);
        ValidateShares(shares);
        await UpdateSettingsAsync(s => s with
        {
            // The mode of a known folder is only changed by SetModeAsync.
            Shares = shares.Select(share => s.Shares.FirstOrDefault(x => x.ShareId == share.ShareId) is { } known
                ? share with { Mode = known.Mode, UploadsAllowed = known.UploadsAllowed }
                : share.WithMode(share.Mode ?? ShareMode.ReadOnly)).ToList(),
        }).ConfigureAwait(false);
        foreach (var id in _serverStates.Keys)
        {
            if (shares.All(s => s.ShareId != id))
            {
                _serverStates.TryRemove(id, out _);
            }
        }

        if (_index is not null)
        {
            await _index.SetSharesAsync(ToIndexed(shares)).ConfigureAwait(false);
        }

        if (_client is not null)
        {
            await _client.SendSharesChangedAsync(BuildSharesChanged(_settings)).ConfigureAwait(false);
        }

        RaiseStatusChanged();
    }

    public Task ExportDiagnosticsAsync(string zipPath)
    {
        var status = GetStatus();
        IndexStatistics? statistics = null;
        if (_database is { } database)
        {
            var file = new FileInfo(_options.Paths.IndexDatabase);
            statistics = new IndexStatistics(file.Exists ? file.Length : 0, database.CurrentSequence(), database.CountFilesWithoutHashes());
        }

        return Task.Run(() => DiagnosticsExporter.Export(zipPath, _options.Paths, status, statistics, _options.Time));
    }

    public async Task SetModeAsync(string shareId, ShareMode mode)
    {
        if (_settings.Shares.All(s => s.ShareId != shareId))
        {
            throw new ArgumentException($"Unknown share '{shareId}'.", nameof(shareId));
        }

        await UpdateSettingsAsync(s => s with
        {
            Shares = s.Shares.Select(x => x.ShareId == shareId ? x.WithMode(mode) : x).ToList(),
        }).ConfigureAwait(false);
        if (_client is not null)
        {
            await _client.SendSharesChangedAsync(BuildSharesChanged(_settings)).ConfigureAwait(false);
        }

        RaiseStatusChanged();
    }

    public async Task<TrashFolderProblem> SetTrashFolderAsync(string? path)
    {
        string? folder = null;
        if (path is not null)
        {
            if (!Path.IsPathFullyQualified(path))
            {
                return TrashFolderProblem.Invalid;
            }

            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (IsInTrash(folder))
            {
                return TrashFolderProblem.Invalid;
            }

            try
            {
                Directory.CreateDirectory(folder);
                var probe = Path.Combine(folder, $"{FileFilter.UploadTempPrefix}{Guid.NewGuid():N}.tmp");
                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                {
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return TrashFolderProblem.NotWritable;
            }
        }

        await UpdateSettingsAsync(s => s with
        {
            TrashFolder = folder,
            FormerTrashFolders = s.FormerTrashFolders.Append(s.TrashFolder).OfType<string>().Where(f => f != folder).Distinct().ToList(),
        }).ConfigureAwait(false);
        if (_client is not null)
        {
            await _client.SendSharesChangedAsync(BuildSharesChanged(_settings)).ConfigureAwait(false);
        }

        RaiseStatusChanged();
        return TrashFolderProblem.None;
    }

    public async Task<PairingResult> PairAsync(Uri serverUrl, string code, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serverUrl);
        if (!PairingLink.TryNormalizeCode(code, out var normalized))
        {
            return new PairingResult(PairingOutcome.InvalidCode, Detail: "Malformed code.");
        }

        using var ca = TlsValidation.LoadCustomCa(_settings.CustomCaFile);
        var result = await _pairing.PairAsync(serverUrl, normalized, _settings.DeviceId, _options.HostName, ca, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return result;
        }

        _tokens.Write(result.DeviceToken!);
        await UpdateSettingsAsync(s => s with
        {
            ServerUrl = serverUrl,
            WebSocketUrl = result.WebSocketUrl,
            ServerDeviceNumber = result.Device,
        }).ConfigureAwait(false);
        _client?.ReconnectNow(dropCurrent: true);
        RaiseStatusChanged();
        return result;
    }

    public async Task UnpairAsync()
    {
        _tokens.Delete();
        _serverStates.Clear();
        await UpdateSettingsAsync(s => s with { ServerDeviceNumber = null }).ConfigureAwait(false);
        _client?.ReconnectNow(dropCurrent: true);
        RaiseStatusChanged();
    }

    public void ReconnectNow() => _client?.ReconnectNow();

    public async Task SetAutoUpdateAsync(bool enabled)
    {
        await UpdateSettingsAsync(s => s with { AutoUpdate = enabled }).ConfigureAwait(false);
        RaiseStatusChanged();
    }

    public void CheckForUpdates() => _updates?.RequestCheck();

    /// <summary>No transfer or file operation runs (an update may be installed now).</summary>
    public bool IsIdle => (_handler?.ActiveStreams ?? 0) == 0 && (_operations?.Active ?? 0) == 0 && (_handler?.Uploads?.ActiveUploads ?? 0) == 0;

    /// <summary>The auto-update service, or null when disabled.</summary>
    public Updates.UpdateService? Updater => _updates;

    public void NotifyResumed()
    {
        ReconnectNow();
        if (_index is { } index)
        {
            // Watchers miss changes while the PC sleeps (and network shares may have been gone).
            _ = RescanAfterResumeAsync(index);
        }
    }

    private async Task RescanAfterResumeAsync(IndexService index)
    {
        try
        {
            await index.RescanAllAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
            Log.ResumeRescanFailed(_loggerFactory.CreateLogger<AgentEngine>(), ex.Message);
        }
    }

    // ---- IAgentClientHost / ISessionHost -----------------------------------------------

    public ConnectionTarget? GetTarget()
    {
        var url = _settings.ResolveWebSocketUrl();
        var token = _tokens.Read();
        if (url is null || token is null)
        {
            return null;
        }

        return new ConnectionTarget(url, token, TlsValidation.LoadCustomCa(_settings.CustomCaFile));
    }

    public HelloBody CreateHello() => new()
    {
        AgentVersion = AgentInfo.Version,
        Protocol = AgentInfo.ProtocolVersions,
        DeviceId = _settings.DeviceId,
        Os = RuntimeInformation.OSDescription,
        Hostname = _options.HostName,
        Shares = BuildShares(_settings),
        Features = ["range", "upload", "hash_quick_xor", "move", "delete"],
        TrashFolder = _settings.TrashFolder,
        MaxParallelStreams = _handler?.MaxParallelStreams ?? 4,
    };

    public HeartbeatBody CreateHeartbeat() => new()
    {
        QueuedChanges = 0,
        HashingPending = _index?.PendingHashes ?? 0,
        Paused = _settings.Paused,
    };

    public void OnServerState(WelcomeBody state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Shares is not null)
        {
            _serverStates.Clear();
            foreach (var share in state.Shares)
            {
                _serverStates[share.ShareId] = share.State;
            }

            TakeOverModes(state.Shares);
        }

        if (state.Hints is not null && _index is not null)
        {
            foreach (var share in _settings.Shares)
            {
                _index.Hasher.SetExclusions(
                    share.ShareId,
                    state.Hints.TryGetValue(share.ShareId, out var hints) ? hints.Exclude : []);
            }
        }

        _lastSync = DateTimeOffset.UtcNow;
        RaiseStatusChanged();
    }

    public bool OnRotateToken(string token, DateTimeOffset? oldValidUntil)
    {
        try
        {
            _tokens.Rotate(token, oldValidUntil);
            return _tokens.Read() == token;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
    }

    public void OnRevoked()
    {
        _tokens.Delete();
        _serverStates.Clear();
        RaiseStatusChanged();
    }

    public void OnUnauthorized() => RaiseStatusChanged();

    public bool TryRestorePreviousToken() => _tokens.TryRestorePrevious(_options.Time.GetUtcNow());

    // ---- IUploadShares ------------------------------------------------------------------

    (UploadAccess Access, string? Root) IUploadShares.GetUploadShare(string shareId)
    {
        var share = GetServableShare(shareId);
        if (share is null)
        {
            return (UploadAccess.UnknownShare, null);
        }

        return GetMode(shareId) >= ShareMode.UploadOnly ? (UploadAccess.Allowed, share.FullRoot) : (UploadAccess.NotAllowed, null);
    }

    // ---- IShareModes --------------------------------------------------------------------

    public ShareMode GetMode(string shareId) =>
        _settings.Shares.FirstOrDefault(s => s.ShareId == shareId)?.EffectiveMode ?? ShareMode.ReadOnly;

    // ---- ITrashSettings -----------------------------------------------------------------

    string? ITrashSettings.TrashFolder => _settings.TrashFolder;

    IReadOnlyList<string> ITrashSettings.AllTrashFolders
    {
        get
        {
            var settings = _settings;
            return settings.TrashFolder is { } current ? [current, .. settings.FormerTrashFolders] : settings.FormerTrashFolders;
        }
    }

    string ITrashSettings.GetShareName(string shareId) =>
        _settings.Shares.FirstOrDefault(s => s.ShareId == shareId)?.Name ?? string.Empty;

    // ---- IShareAccess -------------------------------------------------------------------

    public IndexedShare? GetServableShare(string shareId) =>
        _serverStates.TryGetValue(shareId, out var state) && state == ShareState.Enabled ? _index?.GetShare(shareId) : null;

    // ---- helpers ------------------------------------------------------------------------

    /// <summary>
    /// After the update from a version without modes, a folder gets the mode the server has stored
    /// for it, once. It never allows more than before, e.g. if the server's is newer.
    /// </summary>
    private void TakeOverModes(IReadOnlyList<ShareState> states)
    {
        var modes = new Dictionary<string, ShareMode>(StringComparer.Ordinal);
        foreach (var state in states)
        {
            if (ShareModes.Parse(state.Mode) is { } mode && _settings.Shares.Any(s => s.ShareId == state.ShareId && s.Mode is null))
            {
                modes[state.ShareId] = mode;
            }
        }

        if (modes.Count > 0)
        {
            _ = TakeOverModesAsync(modes);
        }
    }

    private async Task TakeOverModesAsync(Dictionary<string, ShareMode> modes)
    {
        var logger = _loggerFactory.CreateLogger<AgentEngine>();
        try
        {
            await UpdateSettingsAsync(s => s with
            {
                Shares = s.Shares.Select(x =>
                {
                    if (x.Mode is not null || !modes.TryGetValue(x.ShareId, out var mode))
                    {
                        return x;
                    }

                    var lower = mode < x.EffectiveMode ? mode : x.EffectiveMode;
                    Log.ModeTakenOver(logger, lower.ToProtocol(), x.ShareId);
                    return x.WithMode(lower);
                }).ToList(),
            }).ConfigureAwait(false);
            if (_client is not null)
            {
                await _client.SendSharesChangedAsync(BuildSharesChanged(_settings)).ConfigureAwait(false);
            }

            RaiseStatusChanged();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            Log.ModeNotStored(logger, ex.Message);
        }
    }

    private void OnChangesAvailable(string shareId)
    {
        if (_serverStates.TryGetValue(shareId, out var state) && state == ShareState.Enabled)
        {
            _client?.NotifyChanges(shareId);
        }

        RaiseStatusChanged();
    }

    private SharesChangedBody BuildSharesChanged(AgentSettings settings) =>
        new() { Shares = BuildShares(settings), TrashFolder = settings.TrashFolder };

    private List<Share> BuildShares(AgentSettings settings) =>
        settings.Shares.Select(s => new Share
        {
            ShareId = s.ShareId,
            Name = s.Name,
            NativeRoot = s.Path,
            FileSystem = SafeFileSystem(s.Path),
            Mode = s.Mode?.ToProtocol(),
            RecycleBin = _files.HasRecycleBin(s.Path),
            UploadsAllowed = s.EffectiveMode != ShareMode.ReadOnly,
        }).ToList();

    /// <summary>In a folder the agent created in a trash folder.</summary>
    private static bool IsInTrash(string path)
    {
        for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (FileFilter.IsTrash(Path.GetFileName(current)))
            {
                return true;
            }
        }

        return false;
    }

    private string? SafeFileSystem(string path)
    {
        try
        {
            return _identity.GetFileSystem(path);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static List<IndexedShare> ToIndexed(IEnumerable<ShareSettings> shares) =>
        shares.Select(s => new IndexedShare(s.ShareId, s.Path)).ToList();

    internal static void ValidateShares(IReadOnlyList<ShareSettings> shares)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var roots = new List<string>();
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var share in shares)
        {
            if (string.IsNullOrWhiteSpace(share.ShareId) || string.IsNullOrWhiteSpace(share.Name) || string.IsNullOrWhiteSpace(share.Path))
            {
                throw new ArgumentException("Share id, name and path are required.", nameof(shares));
            }

            if (!ids.Add(share.ShareId))
            {
                throw new ArgumentException($"Duplicate share id '{share.ShareId}'.", nameof(shares));
            }

            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(share.Path));
            if (IsInTrash(root))
            {
                throw new ArgumentException($"Folder '{share.Path}' belongs to the trash folder.", nameof(shares));
            }

            foreach (var other in roots)
            {
                if (string.Equals(root, other, comparison)
                    || root.StartsWith(other + Path.DirectorySeparatorChar, comparison)
                    || other.StartsWith(root + Path.DirectorySeparatorChar, comparison))
                {
                    throw new ArgumentException($"Folder '{share.Path}' overlaps with another shared folder.", nameof(shares));
                }
            }

            roots.Add(root);
        }
    }

    private async Task UpdateSettingsAsync(Func<AgentSettings, AgentSettings> update)
    {
        await _settingsLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var updated = update(_settings);
            _settingsStore.Save(updated);
            _settings = updated;
            _settingsError = null;
        }
        finally
        {
            _settingsLock.Release();
        }
    }

    private void RaiseStatusChanged() => StatusChanged?.Invoke();

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        if (_updates is not null)
        {
            await _updates.DisposeAsync().ConfigureAwait(false);
        }

        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
        }

        _operations?.Dispose();
        _index?.Dispose();
        _database?.Dispose();
        _settingsLock.Dispose();
    }
}
