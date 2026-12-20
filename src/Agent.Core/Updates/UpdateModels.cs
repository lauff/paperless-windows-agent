namespace PaperlessAgent.Core.Updates;

/// <summary>Where the auto-update currently stands.</summary>
public enum UpdatePhase
{
    /// <summary>No check yet.</summary>
    Idle,
    Checking,
    UpToDate,

    /// <summary>A newer release exists; it is not installed automatically (auto-update off or not possible).</summary>
    Available,
    Downloading,

    /// <summary>Downloaded and verified; waits until no download or upload runs.</summary>
    WaitingForIdle,

    /// <summary>The installer was started; it stops and restarts the agent.</summary>
    Installing,
    Failed,
}

/// <summary>Snapshot of the auto-update for the tray.</summary>
/// <param name="Phase">Current step.</param>
/// <param name="Version">Version of the release concerned (Available … Failed).</param>
/// <param name="Error">Why the update failed or is not installed automatically.</param>
/// <param name="CheckedAt">Time of the last completed check.</param>
public sealed record UpdateState(UpdatePhase Phase, string? Version = null, string? Error = null, DateTimeOffset? CheckedAt = null)
{
    public static UpdateState Initial { get; } = new(UpdatePhase.Idle);
}

/// <summary>A published release with a signed MSI and its checksum file.</summary>
public sealed record ReleaseInfo(AgentVersion Version, string Tag, string MsiName, Uri MsiUrl, Uri ChecksumsUrl);

/// <summary>Source of the latest stable release (GitHub Releases).</summary>
public interface IReleaseFeed
{
    /// <summary>The latest stable release with an installable package, or null if there is none.</summary>
    Task<ReleaseInfo?> GetLatestAsync(CancellationToken cancellationToken);
}

/// <summary>Result of checking a downloaded package's signature.</summary>
public sealed record PackageVerification(bool Trusted, string? Reason = null)
{
    public static PackageVerification Ok { get; } = new(true);

    public static PackageVerification Refused(string reason) => new(false, reason);
}

/// <summary>Checks that a package is signed by the same publisher as the running agent.</summary>
public interface IPackageVerifier
{
    /// <summary>
    /// False when this installation cannot verify packages (for example an unsigned development
    /// build); updates are then only announced, never installed.
    /// </summary>
    bool CanVerify { get; }

    /// <summary>Why <see cref="CanVerify"/> is false.</summary>
    string? CannotVerifyReason { get; }

    PackageVerification Verify(string packagePath);
}

/// <summary>Starts the installer for a verified package.</summary>
public interface IUpdateInstaller
{
    void Install(string packagePath, string logPath);
}

/// <summary>Auto-update configuration (from the host; null disables the updater).</summary>
public sealed record UpdateOptions
{
    public required IReleaseFeed Feed { get; init; }

    public required IPackageVerifier Verifier { get; init; }

    public required IUpdateInstaller Installer { get; init; }

    /// <summary>For downloads; a default client when null.</summary>
    public HttpClient? Http { get; init; }

    public string CurrentVersion { get; init; } = AgentInfo.Version;

    public TimeSpan FirstCheckDelay { get; init; } = TimeSpan.FromMinutes(2);

    public TimeSpan CheckInterval { get; init; } = TimeSpan.FromDays(1);

    public TimeSpan IdlePollInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Upper bound for a package download.</summary>
    public long MaxPackageBytes { get; init; } = 512L * 1024 * 1024;
}
