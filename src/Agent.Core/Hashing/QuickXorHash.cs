using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace PaperlessAgent.Core.Hashing;

/// <summary>
/// QuickXorHash, the content hash OneDrive/SharePoint report (<c>file.hashes.quickXorHash</c>).
/// Byte <c>k</c> of the input is XORed into a 160-bit register at bit position
/// <c>(k * 11) mod 160</c> (wrapping), then the little-endian 64-bit length is XORed into the
/// last 8 bytes. Bytes with the same <c>k mod 160</c> land on the same position, so the input is
/// first XOR-reduced into 160 byte cells, which makes hashing as fast as reading.
/// Matches <c>sources/hashing.py</c> in lauff/paperless-ngx (shared test vectors).
/// </summary>
public sealed class QuickXorHash
{
    public const int WidthInBits = 160;
    public const int Shift = 11;
    public const int HashSizeInBytes = WidthInBits / 8;

    private readonly byte[] _cells = new byte[WidthInBits];
    private long _length;

    public long Length => _length;

    public void Append(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        var position = (int)(_length % WidthInBits);
        _length += data.Length;

        // Head: bring the position to a block boundary.
        if (position != 0)
        {
            var head = Math.Min(WidthInBits - position, data.Length);
            for (var i = 0; i < head; i++)
            {
                _cells[position + i] ^= data[i];
            }

            data = data[head..];
        }

        // Full blocks: 160 bytes = 20 ulongs.
        var cells = MemoryMarshal.Cast<byte, ulong>(_cells.AsSpan());
        while (data.Length >= WidthInBits)
        {
            var block = MemoryMarshal.Cast<byte, ulong>(data[..WidthInBits]);
            for (var i = 0; i < block.Length; i++)
            {
                cells[i] ^= block[i];
            }

            data = data[WidthInBits..];
        }

        // Tail.
        for (var i = 0; i < data.Length; i++)
        {
            _cells[i] ^= data[i];
        }
    }

    public byte[] GetHash()
    {
        var register = new byte[HashSizeInBytes];
        for (var position = 0; position < WidthInBits; position++)
        {
            var value = _cells[position];
            if (value == 0)
            {
                continue;
            }

            var shift = position * Shift % WidthInBits;
            for (var bit = 0; bit < 8; bit++)
            {
                if ((value & (1 << bit)) == 0)
                {
                    continue;
                }

                var target = (shift + bit) % WidthInBits;
                register[target / 8] ^= (byte)(1 << (target % 8));
            }
        }

        Span<byte> length = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(length, _length);
        for (var i = 0; i < 8; i++)
        {
            register[HashSizeInBytes - 8 + i] ^= length[i];
        }

        return register;
    }

    public string GetHashBase64() => Convert.ToBase64String(GetHash());

    public static string HashBase64(ReadOnlySpan<byte> data)
    {
        var hash = new QuickXorHash();
        hash.Append(data);
        return hash.GetHashBase64();
    }
}
