using System.Text.RegularExpressions;

namespace PaperlessAgent.Core.Diagnostics;

/// <summary>
/// Last line of defense against secrets in log files and diagnostics exports. Log messages are
/// designed never to contain tokens; this additionally masks bearer tokens, token fields,
/// pairing codes and pairing links in any text that is written.
/// </summary>
public static partial class LogRedactor
{
    public const string Mask = "***";

    public static string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = BearerPattern().Replace(text, "${prefix}" + Mask);
        text = TokenFieldPattern().Replace(text, "${prefix}" + Mask);
        text = PairFragmentPattern().Replace(text, "${prefix}" + Mask);
        return text;
    }

    [GeneratedRegex(@"(?<prefix>\bBearer\s+)[^\s""',;]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerPattern();

    [GeneratedRegex(@"(?<prefix>""?\b(?:token|device_token|old_token|pairing_code|authorization)""?\s*[:=]\s*""?)[^\s""',;}&]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TokenFieldPattern();

    [GeneratedRegex(@"(?<prefix>[#?&]pair=)[^\s""'&]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PairFragmentPattern();
}
