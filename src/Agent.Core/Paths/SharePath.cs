using System.Buffers;
using System.Text;

namespace PaperlessAgent.Core.Paths;

/// <summary>Why a protocol path was refused.</summary>
public enum PathRejection
{
    None,
    Empty,
    NotRooted,
    Traversal,
    InvalidCharacter,
    AlternateDataStream,
    DeviceName,
    TrailingDotOrSpace,
    OutsideRoot,
}

/// <summary>
/// Conversions between native paths and protocol paths (POSIX style, relative to the share
/// root, leading <c>/</c>, NFC) and the containment check for paths received from the server.
/// </summary>
public static class SharePath
{
    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "LPT¹", "LPT²", "LPT³",
    };

    private static readonly SearchValues<char> InvalidChars = SearchValues.Create("<>:\"\\|?*");

    /// <summary>Native full path below <paramref name="root"/> → protocol path.</summary>
    public static string ToProtocol(string root, string fullPath)
    {
        var relative = Path.GetRelativePath(root, fullPath);
        if (relative == ".")
        {
            return "/";
        }

        relative = relative.Replace(Path.DirectorySeparatorChar, '/');
        if (Path.AltDirectorySeparatorChar != '/')
        {
            relative = relative.Replace(Path.AltDirectorySeparatorChar, '/');
        }

        return Normalize("/" + relative);
    }

    /// <summary>NFC, single slashes, leading slash, no trailing slash.</summary>
    public static string Normalize(string protocolPath)
    {
        var nfc = protocolPath.Normalize(NormalizationForm.FormC);
        var parts = nfc.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return "/" + string.Join('/', parts);
    }

    /// <summary>Comparison key: NFC, upper-cased when the file system is case-insensitive.</summary>
    public static string Key(string protocolPath, bool caseInsensitive) =>
        caseInsensitive ? protocolPath.ToUpperInvariant() : protocolPath;

    /// <summary>True if <paramref name="path"/> equals <paramref name="folder"/> or lies below it (both keys).</summary>
    public static bool IsAtOrBelow(string path, string folder) =>
        folder == "/" || path == folder || path.StartsWith(folder + "/", StringComparison.Ordinal);

    /// <summary>
    /// Resolves a protocol path from the server against <paramref name="root"/>.
    /// Refuses traversal, alternate data streams, device names, invalid characters and anything
    /// that does not end up strictly inside the root.
    /// </summary>
    public static PathRejection TryResolve(string root, string? protocolPath, out string nativePath)
    {
        nativePath = string.Empty;
        if (string.IsNullOrEmpty(protocolPath))
        {
            return PathRejection.Empty;
        }

        if (protocolPath[0] != '/')
        {
            return PathRejection.NotRooted;
        }

        var normalized = protocolPath.Normalize(NormalizationForm.FormC);
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return PathRejection.Empty;
        }

        foreach (var segment in segments)
        {
            var rejection = CheckSegment(segment);
            if (rejection != PathRejection.None)
            {
                return rejection;
            }
        }

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var combined = Path.GetFullPath(Path.Combine([fullRoot, .. segments]));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!combined.StartsWith(fullRoot + Path.DirectorySeparatorChar, comparison))
        {
            return PathRejection.OutsideRoot;
        }

        nativePath = combined;
        return PathRejection.None;
    }

    private static PathRejection CheckSegment(string segment)
    {
        if (segment is "." or "..")
        {
            return PathRejection.Traversal;
        }

        foreach (var c in segment)
        {
            if (c < 0x20 || c == 0x7F)
            {
                return PathRejection.InvalidCharacter;
            }
        }

        if (segment.Contains(':', StringComparison.Ordinal))
        {
            return PathRejection.AlternateDataStream;
        }

        if (segment.AsSpan().ContainsAny(InvalidChars))
        {
            return PathRejection.InvalidCharacter;
        }

        // Windows strips trailing dots and spaces, so "a." would open "a".
        if (segment.EndsWith('.') || segment.EndsWith(' '))
        {
            return PathRejection.TrailingDotOrSpace;
        }

        var stem = segment;
        var dot = stem.IndexOf('.', StringComparison.Ordinal);
        if (dot >= 0)
        {
            stem = stem[..dot];
        }

        if (DeviceNames.Contains(stem.TrimEnd(' ')))
        {
            return PathRejection.DeviceName;
        }

        return PathRejection.None;
    }
}
