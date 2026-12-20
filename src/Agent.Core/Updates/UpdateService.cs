using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace PaperlessAgent.Core.Updates;

/// <summary>
/// Checks for new releases daily (and on request, e.g. after <c>4426</c>), downloads the MSI to
/// the agent's own data folder, verifies SHA-256 and signature, waits until no transfer runs and
/// starts the installer. Never writes anywhere but <c>&lt;data&gt;/updates</c>.
/// </summary>
public sealed class UpdateService : IAsyncDisposable
{
    private readonly UpdateOptions _options;
    private readonly string _directory;
    private readonly Func<bool> _autoUpdate;
    private readonly Func<bool> _isIdle;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly AgentVersion _current;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private UpdateState _state = UpdateState.Initial;

    public UpdateService(
        UpdateOptions options,
        string directory,
        Func<bool> autoUpdateEnabled,
        Func<bool> isIdle,
        ILogger? logger = null,
        TimeProvider? time = null)
    {
        _options = options;
        _directory = directory;
        _autoUpdate = autoUpdateEnabled;
        _isIdle = isIdle;
        _logger = logger ?? NullLogger.Instance;
        _time = time ?? TimeProvider.System;
        _ownsHttp = options.Http is null;
        _http = options.Http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        _current = AgentVersion.TryParse(options.CurrentVersion, out var v) ? v : new AgentVersion(0, 0, 0);
    }

    public UpdateState State => _state;

    public event Action? StateChanged;

    /// <summary>Starts the daily check loop.</summary>
    public void Start()
    {
        CleanDirectory();
        _loop ??= Task.Run(() => LoopAsync(_stop.Token));
    }

    /// <summary>Asks the loop to check now (tray menu, server requires a newer version).</summary>
    public void RequestCheck() => _wake.Release();

    /// <summary>Runs one check (and, if allowed, download and installation) and returns the final state.</summary>
    public async Task<UpdateState> CheckNowAsync(CancellationToken cancellationToken = default)
    {
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return _state; // a check is already running
        }

        try
        {
            return await RunAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task LoopAsync(CancellationToken stop)
    {
        var delay = _options.FirstCheckDelay;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(delay, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var state = await CheckNowAsync(stop).ConfigureAwait(false);
            if (state.Phase == UpdatePhase.Installing)
            {
                return; // the installer stops this process
            }

            delay = _options.CheckInterval;
        }
    }

    private async Task<UpdateState> RunAsync(CancellationToken cancellationToken)
    {
        string? version = null;
        try
        {
            SetState(new UpdateState(UpdatePhase.Checking, CheckedAt: _state.CheckedAt));
            var release = await _options.Feed.GetLatestAsync(cancellationToken).ConfigureAwait(false);
            var now = _time.GetUtcNow();
            Log.UpdateChecked(_logger, _current.ToString(), release?.Version.ToString() ?? "none");
            if (release is null || release.Version <= _current)
            {
                return SetState(new UpdateState(UpdatePhase.UpToDate, CheckedAt: now));
            }

            version = release.Version.ToString();
            if (!_options.Verifier.CanVerify || !_autoUpdate())
            {
                var reason = _options.Verifier.CanVerify ? "auto-update is turned off" : _options.Verifier.CannotVerifyReason ?? "cannot verify packages";
                Log.UpdateAvailable(_logger, version, reason);
                return SetState(new UpdateState(UpdatePhase.Available, version, _options.Verifier.CanVerify ? null : reason, now));
            }

            SetState(new UpdateState(UpdatePhase.Downloading, version, CheckedAt: now));
            var package = await DownloadAsync(release, cancellationToken).ConfigureAwait(false);
            var verdict = _options.Verifier.Verify(package);
            if (!verdict.Trusted)
            {
                TryDelete(package);
                throw new UpdateRefusedException("signature check failed: " + verdict.Reason);
            }

            Log.UpdateReady(_logger, version);
            SetState(new UpdateState(UpdatePhase.WaitingForIdle, version, CheckedAt: now));
            while (!_isIdle())
            {
                await Task.Delay(_options.IdlePollInterval, _time, cancellationToken).ConfigureAwait(false);
            }

            Log.UpdateInstalling(_logger, version);
            _options.Installer.Install(package, Path.Combine(_directory, $"install-{release.Version}.log"));
            return SetState(new UpdateState(UpdatePhase.Installing, version, CheckedAt: now));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is UpdateRefusedException or HttpRequestException or IOException or System.Text.Json.JsonException
            or InvalidOperationException or UnauthorizedAccessException or TaskCanceledException or System.ComponentModel.Win32Exception)
        {
            Log.UpdateFailed(_logger, version, ex.Message);
            return SetState(new UpdateState(UpdatePhase.Failed, version, ex.Message, _time.GetUtcNow()));
        }
    }

    /// <summary>Downloads the MSI into the updates folder and checks it against SHA256SUMS.txt.</summary>
    private async Task<string> DownloadAsync(ReleaseInfo release, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_directory);
        var checksums = await GetSmallTextAsync(release.ChecksumsUrl, cancellationToken).ConfigureAwait(false);
        var expected = GitHubReleaseFeed.FindChecksum(checksums, release.MsiName)
            ?? throw new UpdateRefusedException($"{release.MsiName} is not listed in {GitHubReleaseFeed.ChecksumsName}");

        var target = Path.Combine(_directory, release.MsiName);
        var partial = target + ".partial";
        try
        {
            using var response = await _http.GetAsync(release.MsiUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > _options.MaxPackageBytes)
            {
                throw new UpdateRefusedException("package too large");
            }

            var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None);
            await using (source.ConfigureAwait(false))
            await using (file.ConfigureAwait(false))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > _options.MaxPackageBytes)
                    {
                        throw new UpdateRefusedException("package too large");
                    }

                    sha.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }

                var actual = Convert.ToHexStringLower(sha.GetHashAndReset());
                if (!string.Equals(actual, expected, StringComparison.Ordinal))
                {
                    throw new UpdateRefusedException("SHA-256 does not match SHA256SUMS.txt");
                }
            }

            File.Move(partial, target, overwrite: true);
            return target;
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
    }

    private async Task<string> GetSmallTextAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var streamScope = stream.ConfigureAwait(false);
        var buffer = new byte[64 * 1024];
        var length = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false)) > 0)
        {
            length += read;
            if (length == buffer.Length)
            {
                throw new UpdateRefusedException($"{GitHubReleaseFeed.ChecksumsName} too large");
            }
        }

        return System.Text.Encoding.UTF8.GetString(buffer, 0, length);
    }

    /// <summary>Removes packages and logs of earlier updates (older than a week).</summary>
    private void CleanDirectory()
    {
        if (!Directory.Exists(_directory))
        {
            return;
        }

        var cutoff = _time.GetUtcNow().UtcDateTime - TimeSpan.FromDays(7);
        foreach (var file in Directory.EnumerateFiles(_directory))
        {
            if (file.EndsWith(".partial", StringComparison.Ordinal) || File.GetLastWriteTimeUtc(file) < cutoff)
            {
                TryDelete(file);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private UpdateState SetState(UpdateState state)
    {
        _state = state;
        StateChanged?.Invoke();
        return state;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _stop.Dispose();
        _gate.Dispose();
        _wake.Dispose();
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    private sealed class UpdateRefusedException(string message) : Exception(message);
}
