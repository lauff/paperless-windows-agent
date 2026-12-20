namespace PaperlessAgent.Core.Platform;

/// <summary>Stable file identities (survive renames and moves on the same volume).</summary>
public interface IFileIdentityProvider
{
    /// <summary>
    /// Stable id <c>&lt;volume&gt;:&lt;file id&gt;</c> in hex, or null if the file system has no
    /// stable ids or the file cannot be queried. Must never open the file for reading or writing.
    /// </summary>
    string? GetFileId(string fullPath);

    /// <summary>File system name of the volume that holds <paramref name="path"/> (e.g. NTFS), or null.</summary>
    string? GetFileSystem(string path);

    /// <summary>True if ids on that file system are stable across renames.</summary>
    bool HasStableIds(string path);
}

public static class FileIdentityProviders
{
    /// <summary>The best provider for the current OS.</summary>
    public static IFileIdentityProvider ForCurrentOs()
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsFileIdentityProvider();
        }

        if (OperatingSystem.IsLinux())
        {
            return new LinuxFileIdentityProvider();
        }

        return NullFileIdentityProvider.Instance;
    }
}

/// <summary>No stable ids (FAT, unknown platforms). Moves are then reported as delete + create.</summary>
public sealed class NullFileIdentityProvider : IFileIdentityProvider
{
    public static NullFileIdentityProvider Instance { get; } = new();

    public string? GetFileId(string fullPath) => null;

    public string? GetFileSystem(string path) => null;

    public bool HasStableIds(string path) => false;
}
