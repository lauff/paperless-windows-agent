using System.Text;
using System.Text.RegularExpressions;

namespace PaperlessAgent.Core.Paths;

/// <summary>
/// Glob over protocol paths, as used in server hints: <c>*</c> (within a segment), <c>?</c>,
/// <c>**</c> (any number of segments). A pattern with a leading <c>/</c> is anchored at the share
/// root; without it, it matches at any depth. Case-insensitive.
/// </summary>
public sealed class PathPattern
{
    private readonly Regex _regex;

    public PathPattern(string pattern)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        Pattern = pattern;
        var anchored = pattern.StartsWith('/') ? pattern : "**/" + pattern;
        _regex = new Regex(ToRegex(anchored), RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    }

    public string Pattern { get; }

    public bool IsMatch(string protocolPath) => _regex.IsMatch(protocolPath);

    public static bool AnyMatch(IEnumerable<PathPattern> patterns, string protocolPath) =>
        patterns.Any(p => p.IsMatch(protocolPath));

    private static string ToRegex(string glob)
    {
        var sb = new StringBuilder("^");
        var trimmed = glob.TrimStart('/');
        sb.Append('/');
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (c == '*' && i + 1 < trimmed.Length && trimmed[i + 1] == '*')
            {
                var slashAfter = i + 2 < trimmed.Length && trimmed[i + 2] == '/';
                if (slashAfter)
                {
                    sb.Append("(?:[^/]*/)*");
                    i += 2;
                }
                else
                {
                    sb.Append(".*");
                    i += 1;
                }
            }
            else if (c == '*')
            {
                sb.Append("[^/]*");
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        sb.Append('$');
        return sb.ToString();
    }
}
