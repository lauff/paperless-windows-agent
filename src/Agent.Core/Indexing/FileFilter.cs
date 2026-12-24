namespace PaperlessAgent.Core.Indexing;

/// <summary>Which files and folders the agent indexes and serves. Shared by scanner and handlers.</summary>
public static class FileFilter
{
    /// <summary>Prefix of temp files the upload handler creates in the upload target.</summary>
    public const string UploadTempPrefix = ".paperless-upload-";

    /// <summary>
    /// Prefix of the folders the agent creates in the trash folder. A folder with such a name is
    /// never indexed, served or a target, wherever it is and whatever path leads to it.
    /// </summary>
    public const string TrashPrefix = ".paperless-trash";

    // FILE_ATTRIBUTE_RECALL_ON_OPEN and FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS.
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    public static bool IsTrash(ReadOnlySpan<char> name) => name.StartsWith(TrashPrefix, StringComparison.OrdinalIgnoreCase);

    public static bool IncludeDirectory(ReadOnlySpan<char> name, FileAttributes attributes, ScanOptions options)
    {
        if (IsTrash(name))
        {
            return false;
        }

        // Never follow reparse points (symlinks, junctions): they may lead out of the share.
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            return false;
        }

        return !options.SkipHiddenAndSystem || (attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0;
    }

    public static bool IncludeFile(ReadOnlySpan<char> name, FileAttributes attributes, ScanOptions options)
    {
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
        {
            return false;
        }

        if (options.SkipHiddenAndSystem && (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
        {
            return false;
        }

        if (options.SkipCloudPlaceholders && IsCloudPlaceholder(attributes))
        {
            return false;
        }

        return !name.StartsWith(UploadTempPrefix, StringComparison.Ordinal);
    }

    public static bool IsCloudPlaceholder(FileAttributes attributes) =>
        (attributes & (FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess)) != 0;

    /// <summary>
    /// True if every folder between <paramref name="root"/> (exclusive) and the file is an
    /// included directory (exists, no reparse point, not hidden/system when skipped).
    /// </summary>
    public static bool AncestorsAllowed(string root, string nativePath, bool caseInsensitive, ScanOptions options)
    {
        var comparison = caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var parent = Path.GetDirectoryName(nativePath);
        while (parent is not null && parent.Length > root.Length && parent.StartsWith(root, comparison))
        {
            if (!Directory.Exists(parent) || !IncludeDirectory(Path.GetFileName(parent), new DirectoryInfo(parent).Attributes, options))
            {
                return false;
            }

            parent = Path.GetDirectoryName(parent);
        }

        return true;
    }
}
