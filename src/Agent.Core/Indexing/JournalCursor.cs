using System.Globalization;

namespace PaperlessAgent.Core.Indexing;

/// <summary>
/// Opaque cursor for <c>changes</c>: <c>j:&lt;index epoch&gt;.&lt;sequence&gt;</c>. The epoch changes
/// when the index database is recreated, so cursors from an older index are answered with
/// <c>reset</c> instead of being misinterpreted.
/// </summary>
public readonly record struct JournalCursor(string Epoch, long Sequence)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"j:{Epoch}.{Sequence}");

    public static bool TryParse(string? text, out JournalCursor cursor)
    {
        cursor = default;
        if (text is null || !text.StartsWith("j:", StringComparison.Ordinal))
        {
            return false;
        }

        var dot = text.LastIndexOf('.');
        if (dot <= 2 || dot == text.Length - 1)
        {
            return false;
        }

        if (!long.TryParse(text.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var seq))
        {
            return false;
        }

        cursor = new JournalCursor(text[2..dot], seq);
        return true;
    }
}
