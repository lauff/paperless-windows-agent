namespace PaperlessAgent.Core.Pairing;

/// <summary>
/// Parses what the user pastes: the combined form <c>https://paperless.example.com/#pair=ABCD-EFGH</c>
/// or a server URL and a code separately. Codes are 8 Crockford Base32 characters; dashes,
/// spaces and case are ignored and the usual look-alikes (O→0, I/L→1) are mapped.
/// </summary>
public static class PairingLink
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static bool TryParse(string? text, out Uri serverUrl, out string code)
    {
        serverUrl = null!;
        code = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        var marker = trimmed.IndexOf("#pair=", StringComparison.OrdinalIgnoreCase);
        if (marker < 0)
        {
            return false;
        }

        return TryParseServerUrl(trimmed[..marker], out serverUrl) && TryNormalizeCode(trimmed[(marker + 6)..], out code);
    }

    public static bool TryParseServerUrl(string? text, out Uri serverUrl)
    {
        serverUrl = null!;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var candidate = text.Trim();
        if (!candidate.Contains("://", StringComparison.Ordinal))
        {
            candidate = "https://" + candidate;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")
            || string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        var builder = new UriBuilder(uri) { Query = string.Empty, Fragment = string.Empty };
        if (!builder.Path.EndsWith('/'))
        {
            builder.Path += "/";
        }

        serverUrl = builder.Uri;
        return true;
    }

    public static bool TryNormalizeCode(string? text, out string code)
    {
        code = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var chars = new List<char>(8);
        foreach (var raw in text.Trim().ToUpperInvariant())
        {
            var c = raw switch
            {
                'O' => '0',
                'I' or 'L' => '1',
                _ => raw,
            };
            if (c is '-' or ' ')
            {
                continue;
            }

            if (!Alphabet.Contains(c, StringComparison.Ordinal))
            {
                return false;
            }

            chars.Add(c);
        }

        if (chars.Count != 8)
        {
            return false;
        }

        code = new string([.. chars]);
        return true;
    }

    /// <summary>Display form <c>ABCD-EFGH</c>.</summary>
    public static string Format(string code) => code.Length == 8 ? code[..4] + "-" + code[4..] : code;
}
