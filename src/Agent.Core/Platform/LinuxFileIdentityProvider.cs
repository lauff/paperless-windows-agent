using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PaperlessAgent.Core.Platform;

/// <summary>
/// Linux: device + inode via <c>statx</c> (fixed struct layout on all architectures).
/// Only used for development and tests; the product runs on Windows.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed partial class LinuxFileIdentityProvider : IFileIdentityProvider
{
    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const uint StatxIno = 0x100;
    private const uint StatxBtime = 0x800;

    public string? GetFileId(string fullPath)
    {
        Span<byte> buffer = stackalloc byte[256];
        unsafe
        {
            fixed (byte* p = buffer)
            {
                if (Statx(AtFdCwd, fullPath, AtSymlinkNoFollow, StatxIno | StatxBtime, p) != 0)
                {
                    return null;
                }
            }
        }

        // Inodes are reused quickly after a delete; the birth time (kept on rename) tells a new
        // file apart from the old one, like the sequence number in NTFS file ids.
        var mask = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        var birth = (mask & StatxBtime) != 0
            ? ((ulong)BinaryPrimitives.ReadInt64LittleEndian(buffer[80..]) * 1_000_000_000UL) + BinaryPrimitives.ReadUInt32LittleEndian(buffer[88..])
            : 0UL;
        var inode = BinaryPrimitives.ReadUInt64LittleEndian(buffer[32..]);
        var devMajor = BinaryPrimitives.ReadUInt32LittleEndian(buffer[136..]);
        var devMinor = BinaryPrimitives.ReadUInt32LittleEndian(buffer[140..]);
        var device = ((ulong)devMajor << 32) | devMinor;
        return string.Create(CultureInfo.InvariantCulture, $"{device:x16}:{birth:x16}{inode:x16}");
    }

    public string? GetFileSystem(string path) => "linux";

    public bool HasStableIds(string path) => true;

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int Statx(int dirfd, string path, int flags, uint mask, byte* buffer);
}
