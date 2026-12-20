using System.Globalization;

namespace PaperlessAgent.Core.Updates;

/// <summary>A semantic version <c>X.Y.Z[-pre]</c> (build metadata after <c>+</c> is ignored).</summary>
public sealed record AgentVersion(int Major, int Minor, int Patch, string? PreRelease = null) : IComparable<AgentVersion>
{
    public static bool TryParse(string? text, out AgentVersion version)
    {
        version = new AgentVersion(0, 0, 0);
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var s = text.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
        {
            s = s[1..];
        }

        var plus = s.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0)
        {
            s = s[..plus];
        }

        string? pre = null;
        var dash = s.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0)
        {
            pre = s[(dash + 1)..];
            s = s[..dash];
            if (pre.Length == 0)
            {
                return false;
            }
        }

        var parts = s.Split('.');
        if (parts.Length != 3
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
        {
            return false;
        }

        version = new AgentVersion(major, minor, patch, pre);
        return true;
    }

    public static AgentVersion Parse(string text) =>
        TryParse(text, out var v) ? v : throw new FormatException($"Not a version: '{text}'.");

    public bool IsPreRelease => PreRelease is not null;

    /// <summary>Numeric part only, as Windows Installer versions it.</summary>
    public string Core => $"{Major}.{Minor}.{Patch}";

    public int CompareTo(AgentVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var c = Major.CompareTo(other.Major);
        if (c == 0)
        {
            c = Minor.CompareTo(other.Minor);
        }

        if (c == 0)
        {
            c = Patch.CompareTo(other.Patch);
        }

        if (c != 0)
        {
            return c;
        }

        // A pre-release sorts before its release; pre-releases compare ordinally (enough for rc.N).
        return (PreRelease, other.PreRelease) switch
        {
            (null, null) => 0,
            (null, _) => 1,
            (_, null) => -1,
            _ => string.CompareOrdinal(PreRelease, other.PreRelease),
        };
    }

    public static bool operator >(AgentVersion a, AgentVersion b) => a.CompareTo(b) > 0;

    public static bool operator <(AgentVersion a, AgentVersion b) => a.CompareTo(b) < 0;

    public static bool operator >=(AgentVersion a, AgentVersion b) => a.CompareTo(b) >= 0;

    public static bool operator <=(AgentVersion a, AgentVersion b) => a.CompareTo(b) <= 0;

    public override string ToString() => PreRelease is null ? Core : $"{Core}-{PreRelease}";
}
