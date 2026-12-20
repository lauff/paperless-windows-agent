using System.Buffers.Binary;

namespace PaperlessAgent.Core.Protocol;

/// <summary>
/// Binary frame: stream id (16 bytes, UUID in RFC 4122 byte order) · seq (uint32 big endian) · payload (≤ 256 KiB).
/// </summary>
public static class BinaryFrame
{
    public static int Write(Span<byte> destination, Guid streamId, uint sequence, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > ProtocolLimits.MaxChunkPayload)
        {
            throw new ArgumentException("Chunk payload too large.", nameof(payload));
        }

        if (!streamId.TryWriteBytes(destination[..16], bigEndian: true, out _))
        {
            throw new ArgumentException("Destination too small.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt32BigEndian(destination[16..20], sequence);
        payload.CopyTo(destination[ProtocolLimits.BinaryHeaderSize..]);
        return ProtocolLimits.BinaryHeaderSize + payload.Length;
    }

    public static bool TryRead(ReadOnlySpan<byte> frame, out Guid streamId, out uint sequence, out ReadOnlySpan<byte> payload)
    {
        streamId = default;
        sequence = 0;
        payload = default;
        if (frame.Length < ProtocolLimits.BinaryHeaderSize
            || frame.Length > ProtocolLimits.BinaryHeaderSize + ProtocolLimits.MaxChunkPayload)
        {
            return false;
        }

        streamId = new Guid(frame[..16], bigEndian: true);
        sequence = BinaryPrimitives.ReadUInt32BigEndian(frame[16..20]);
        payload = frame[ProtocolLimits.BinaryHeaderSize..];
        return true;
    }
}
