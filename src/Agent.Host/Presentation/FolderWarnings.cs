using PaperlessAgent.Core.Platform;
using K = PaperlessAgent.Host.Presentation.Strings.Keys;

namespace PaperlessAgent.Host.Presentation;

public enum FolderWarningKind
{
    NotFound,
    CloudSynced,
    NetworkDrive,
    NoStableIds,
    Overlap,
}

public sealed record FolderWarning(FolderWarningKind Kind, string Text);

/// <summary>Warnings shown when the user adds a folder (#10).</summary>
public static class FolderWarnings
{
    /// <summary>Environment variables OneDrive sets to its sync roots.</summary>
    private static readonly string[] OneDriveVariables = ["OneDrive", "OneDriveConsumer", "OneDriveCommercial"];

    public static IReadOnlyList<FolderWarning> Analyze(
        string folder,
        IEnumerable<string> existingShares,
        IFileIdentityProvider identity,
        Func<string, string?>? environment = null,
        Func<string, bool>? isNetworkDrive = null)
    {
        ArgumentNullException.ThrowIfNull(identity);
        environment ??= Environment.GetEnvironmentVariable;
        isNetworkDrive ??= IsNetworkDrive;
        var warnings = new List<FolderWarning>();
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (!Directory.Exists(full))
        {
            warnings.Add(new FolderWarning(FolderWarningKind.NotFound, Strings.Get(K.WarningNotFound)));
        }

        foreach (var other in existingShares.Select(s => Path.TrimEndingDirectorySeparator(Path.GetFullPath(s))))
        {
            if (string.Equals(full, other, comparison)
                || full.StartsWith(other + Path.DirectorySeparatorChar, comparison)
                || other.StartsWith(full + Path.DirectorySeparatorChar, comparison))
            {
                warnings.Add(new FolderWarning(FolderWarningKind.Overlap, Strings.Get(K.WarningOverlap)));
                break;
            }
        }

        foreach (var variable in OneDriveVariables)
        {
            var root = environment(variable);
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            var oneDrive = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (string.Equals(full, oneDrive, comparison) || full.StartsWith(oneDrive + Path.DirectorySeparatorChar, comparison))
            {
                warnings.Add(new FolderWarning(FolderWarningKind.CloudSynced, Strings.Get(K.WarningCloudSynced)));
                break;
            }
        }

        if (isNetworkDrive(full))
        {
            warnings.Add(new FolderWarning(FolderWarningKind.NetworkDrive, Strings.Get(K.WarningNetworkDrive)));
        }

        if (Directory.Exists(full) && !identity.HasStableIds(full))
        {
            warnings.Add(new FolderWarning(
                FolderWarningKind.NoStableIds,
                Strings.Format(K.WarningNoStableIds, identity.GetFileSystem(full) ?? "?")));
        }

        return warnings;
    }

    public static bool IsNetworkDrive(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return true;
        }

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var root = Path.GetPathRoot(path);
            return root is not null && new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            return false;
        }
    }
}
