using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace PaperlessAgent.Core.Platform;

/// <summary>
/// NTFS/ReFS: <c>FILE_ID_INFO</c> (64-bit volume serial + 128-bit file id) via
/// <c>GetFileInformationByHandleEx</c>. The handle is opened with <c>FILE_READ_ATTRIBUTES</c> only
/// (no data access), full sharing and without following reparse points.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsFileIdentityProvider : IFileIdentityProvider
{
    private const uint FileReadAttributes = 0x80;
    private const uint FileShareAll = 0x1 | 0x2 | 0x4;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const int FileIdInfoClass = 18;

    private static readonly HashSet<string> StableFileSystems = new(StringComparer.OrdinalIgnoreCase) { "NTFS", "ReFS" };
    private readonly ConcurrentDictionary<string, string?> _fileSystems = new(StringComparer.OrdinalIgnoreCase);

    public string? GetFileId(string fullPath)
    {
        using var handle = CreateFileW(
            fullPath, FileReadAttributes, FileShareAll, IntPtr.Zero, OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        return handle.IsInvalid ? null : GetFileId(handle);
    }

    /// <summary>The id of an open file.</summary>
    internal static string? GetFileId(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, FileIdInfoClass, out var info, (uint)Marshal.SizeOf<FileIdInfo>()))
        {
            return null;
        }

        return Format(info.VolumeSerialNumber, info.FileIdLow, info.FileIdHigh);
    }

    /// <summary>Hex form: 16 digits volume serial, 32 digits file id (high part first).</summary>
    internal static string Format(ulong volume, ulong idLow, ulong idHigh) =>
        string.Create(CultureInfo.InvariantCulture, $"{volume:x16}:{idHigh:x16}{idLow:x16}");

    public string? GetFileSystem(string path)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        if (string.IsNullOrEmpty(root))
        {
            return null;
        }

        return _fileSystems.GetOrAdd(root, static r =>
        {
            var fileSystem = new char[261];
            return GetVolumeInformationW(
                    r.EndsWith('\\') ? r : r + "\\", null, 0, out _, out _, out _, fileSystem, (uint)fileSystem.Length)
                ? new string(fileSystem).TrimEnd('\0')
                : null;
        });
    }

    public bool HasStableIds(string path)
    {
        var fs = GetFileSystem(path);
        return fs is not null && StableFileSystems.Contains(fs);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(
        SafeFileHandle file, int fileInformationClass, out FileIdInfo info, uint bufferSize);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformationW(
        string rootPathName, char[]? volumeNameBuffer, uint volumeNameSize, out uint volumeSerialNumber,
        out uint maximumComponentLength, out uint fileSystemFlags,
        [Out] char[] fileSystemNameBuffer, uint fileSystemNameSize);
}
