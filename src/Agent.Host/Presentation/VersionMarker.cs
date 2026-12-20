namespace PaperlessAgent.Host.Presentation;

/// <summary>
/// Remembers the last version that ran (<c>&lt;data&gt;/last-version.txt</c>) so the tray can say
/// "updated to X" once after an update.
/// </summary>
public static class VersionMarker
{
    /// <summary>
    /// Records <paramref name="current"/> and returns the previous version if it differs
    /// (null on first run or when unchanged).
    /// </summary>
    public static string? RecordAndGetPrevious(string markerFile, string current)
    {
        string? previous = null;
        try
        {
            if (File.Exists(markerFile))
            {
                previous = File.ReadAllText(markerFile).Trim();
            }

            if (previous != current)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(markerFile)!);
                File.WriteAllText(markerFile, current);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return string.IsNullOrEmpty(previous) || previous == current ? null : previous;
    }
}
