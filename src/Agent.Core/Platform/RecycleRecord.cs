using System.Buffers.Binary;
using System.Text;

namespace PaperlessAgent.Core.Platform;

/// <summary>
/// Content of a <c>$I…</c> file in the Windows Recycle Bin: version, size, time of deletion and the
/// original path (version 1 up to Windows 8.1: 260 characters; version 2: with its length).
/// </summary>
internal sealed record RecycleRecord(long Size, string OriginalPath)
{
    public const int MaxLength = 128 * 1024;

    private const int HeaderLength = 24;

    public static RecycleRecord? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderLength)
        {
            return null;
        }

        var path = data[HeaderLength..];
        switch (BinaryPrimitives.ReadInt64LittleEndian(data))
        {
            case 1:
                break;
            case 2 when path.Length >= sizeof(int):
                var length = BinaryPrimitives.ReadInt32LittleEndian(path);
                path = path[sizeof(int)..];
                if (length < 0 || length > path.Length / sizeof(char))
                {
                    return null;
                }

                path = path[..(length * sizeof(char))];
                break;
            default:
                return null;
        }

        var text = Encoding.Unicode.GetString(path);
        var end = text.IndexOf('\0', StringComparison.Ordinal);
        text = end < 0 ? text : text[..end];
        return text.Length == 0 ? null : new RecycleRecord(BinaryPrimitives.ReadInt64LittleEndian(data[8..]), text);
    }
}
