using System.Globalization;
using PaperlessAgent.Core.Indexing;
using PaperlessAgent.Core.Paths;
using PaperlessAgent.Core.Platform;

namespace PaperlessAgent.Core.Handlers;

/// <summary>The trash folder the user selected, one for all shared folders.</summary>
public interface ITrashSettings
{
    /// <summary>Null = switched off.</summary>
    string? TrashFolder { get; }

    /// <summary>The current trash folder and those used before.</summary>
    IReadOnlyList<string> AllTrashFolders { get; }

    /// <summary>Display name of a share.</summary>
    string GetShareName(string shareId);
}

/// <summary>A file in the trash folder.</summary>
/// <param name="TrashPath">Relative to the trash folder, with <c>/</c>.</param>
/// <param name="NativePath">Where it is.</param>
/// <param name="File">The file as it is now; after a copy it has a new id.</param>
internal sealed record TrashedFile(string TrashPath, string NativePath, ExpectedFile File);

/// <summary>
/// The Paperless trash folder, for drives without a recycle bin. Every share has a folder of its own
/// in it, <c>.paperless-trash &lt;name&gt; (&lt;id&gt;)</c>, with the folders of the share below. So a file
/// can be traced back to its share, also by the user, and is never indexed (<see cref="FileFilter.IsTrash"/>).
/// Nothing outside these folders is touched.
/// </summary>
internal sealed class TrashFolder(ITrashSettings settings, IFileOperations files, IFileIdentityProvider identity)
{
    private const int MaxNameAttempts = 1000;
    private const int MaxShareNameLength = 40;

    private static readonly char[] InvalidNameChars = [.. "<>:\"/\\|?*"];

    private readonly VerifiedCopy _copy = new(files, identity);

    public bool IsEnabled => settings.TrashFolder is not null;

    /// <summary>Moves a file into the trash folder, or copies it there if it is on another volume.</summary>
    public TrashedFile Put(IndexedShare share, string path, ExpectedFile expected)
    {
        var root = Path.TrimEndingDirectorySeparator(settings.TrashFolder!);
        RequireDrive(root);
        Directory.CreateDirectory(root);
        var folder = Path.Combine(root, FolderName(share), Path.GetDirectoryName(Path.GetRelativePath(share.FullRoot, path)) ?? string.Empty);
        if (HasLink(root, folder))
        {
            throw new FileOperationException(FileOperationError.Refused, "The trash folder contains a link.");
        }

        var created = new List<string>();
        try
        {
            TargetFolder.Create(root, folder, created);
            for (var attempt = 0; attempt < MaxNameAttempts; attempt++)
            {
                var target = Path.Combine(folder, NumberedName(Path.GetFileName(path), attempt));
                if (File.Exists(target) || Directory.Exists(target))
                {
                    continue;
                }

                try
                {
                    Move(path, target, expected);
                }
                catch (FileOperationException ex) when (ex.Error == FileOperationError.NameTaken)
                {
                    continue;
                }

                created.Clear();
                return Describe(root, target);
            }
        }
        finally
        {
            RemoveEmpty(created);
        }

        throw new FileOperationException(FileOperationError.Refused, "No free name in the trash folder.");
    }

    /// <summary>The native path of a file the server knows by its path in the trash folder.</summary>
    public string Locate(IndexedShare share, string trashPath, ExpectedFile expected)
    {
        var changed = false;
        var offline = false;
        foreach (var root in settings.AllTrashFolders.Select(Path.TrimEndingDirectorySeparator))
        {
            var rejection = SharePath.TryResolve(root, trashPath, out var native);
            if (rejection != PathRejection.None || !BelongsTo(share, root, native))
            {
                throw new FileOperationException(FileOperationError.Refused, "Not a file of this share in the trash folder.");
            }

            if (!DriveExists(root))
            {
                offline = true;
            }
            else if (File.Exists(native) && !HasLink(root, native))
            {
                if (Matches(native, expected))
                {
                    return native;
                }

                changed = true;
            }
        }

        throw changed ? new FileOperationException(FileOperationError.Changed, "The file in the trash folder was changed.")
            : offline ? new FileOperationException(FileOperationError.Temporary, "The trash folder is not available.")
            : new FileOperationException(FileOperationError.NotFound, "The file is not in the trash folder any more.");
    }

    /// <summary>Looks for a file that was deleted at <paramref name="path"/>. After a copy its id is a new one.</summary>
    public TrashedFile? Find(IndexedShare share, string path, ExpectedFile expected)
    {
        var relative = Path.GetRelativePath(share.FullRoot, path);
        var offline = false;
        foreach (var root in settings.AllTrashFolders.Select(Path.TrimEndingDirectorySeparator))
        {
            if (!DriveExists(root))
            {
                offline = true;
                continue;
            }

            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var shareFolder in Directory.EnumerateDirectories(root).Where(d => IsFolderOf(share, Path.GetFileName(d))))
            {
                var folder = Path.Combine(shareFolder, Path.GetDirectoryName(relative) ?? string.Empty);
                if (!Directory.Exists(folder) || HasLink(root, folder))
                {
                    continue;
                }

                foreach (var native in Directory.EnumerateFiles(folder).Where(f => IsNumberedName(Path.GetFileName(f), Path.GetFileName(path), share)))
                {
                    if (!HasLink(root, native) && Matches(native, expected with { FileId = null }))
                    {
                        return Describe(root, native);
                    }
                }
            }
        }

        return offline ? throw new FileOperationException(FileOperationError.Temporary, "The trash folder is not available.") : null;
    }

    /// <summary>Moves a file out of the trash folder; never replaces one.</summary>
    public void Restore(string trashed, string target, ExpectedFile expected)
    {
        Move(trashed, target, expected);
        RemoveEmptyParents(trashed);
    }

    /// <summary>Deletes a file found by <see cref="Locate"/> for good.</summary>
    public void Purge(string trashed, ExpectedFile expected)
    {
        files.Delete(trashed, expected);
        RemoveEmptyParents(trashed);
    }

    private void Move(string source, string target, ExpectedFile expected)
    {
        try
        {
            files.Move(source, target, expected);
        }
        catch (FileOperationException ex) when (ex.Error == FileOperationError.OtherVolume)
        {
            _copy.Move(source, target, expected);
        }
    }

    private TrashedFile Describe(string root, string native) => new(SharePath.ToProtocol(root, native), native, _copy.Describe(native));

    private bool Matches(string native, ExpectedFile expected)
    {
        var actual = _copy.Describe(native);
        return expected.HasSameContent(actual.Size, actual.Modified.UtcDateTime)
               && (expected.FileId is null || actual.FileId is null || expected.FileId == actual.FileId);
    }

    private string FolderName(IndexedShare share)
    {
        var name = new string(settings.GetShareName(share.ShareId).Select(c => char.IsControl(c) || InvalidNameChars.Contains(c) ? '_' : c).ToArray());
        name = name.Normalize();
        return $"{FileFilter.TrashPrefix} {(name.Length > MaxShareNameLength ? name[..MaxShareNameLength] : name).Trim()} {IdSuffix(share)}";
    }

    /// <summary>The share may have been renamed, so only the id counts.</summary>
    private static bool IsFolderOf(IndexedShare share, string name) =>
        FileFilter.IsTrash(name) && name.EndsWith(IdSuffix(share), StringComparison.Ordinal);

    private static string IdSuffix(IndexedShare share)
    {
        var id = share.ShareId.StartsWith("s-", StringComparison.Ordinal) ? share.ShareId[2..] : share.ShareId;
        return $"({(id.Length > 12 ? id[..12] : id)})";
    }

    private static bool BelongsTo(IndexedShare share, string root, string native)
    {
        var segments = Path.GetRelativePath(root, native).Split(Path.DirectorySeparatorChar);
        return segments.Length > 1 && IsFolderOf(share, segments[0]);
    }

    private static string NumberedName(string name, int attempt) => attempt == 0
        ? name
        : string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileNameWithoutExtension(name)} (PPL-{attempt}){Path.GetExtension(name)}");

    /// <summary>Whether <see cref="NumberedName"/> gives <paramref name="candidate"/> for the name.</summary>
    private static bool IsNumberedName(string candidate, string name, IndexedShare share)
    {
        var comparison = share.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(candidate, name, comparison))
        {
            return true;
        }

        var start = Path.GetFileNameWithoutExtension(name) + " (PPL-";
        var end = ")" + Path.GetExtension(name);
        return candidate.Length > start.Length + end.Length
               && candidate.StartsWith(start, comparison)
               && candidate.EndsWith(end, comparison)
               && candidate.AsSpan()[start.Length..^end.Length].IndexOfAnyExceptInRange('0', '9') < 0;
    }

    /// <summary>A link between the trash folder and the path could lead anywhere.</summary>
    private static bool HasLink(string root, string path)
    {
        for (var current = path; current.Length > root.Length; current = Path.GetDirectoryName(current)!)
        {
            if (Path.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>False for a drive that is unplugged or not connected.</summary>
    private static bool DriveExists(string root) => Directory.Exists(root) || Directory.Exists(Path.GetPathRoot(root));

    private static void RequireDrive(string root)
    {
        if (!DriveExists(root))
        {
            throw new FileOperationException(FileOperationError.Temporary, "The trash folder is not available.");
        }
    }

    /// <summary>Removes the folders of the share that are empty now, up to its own folder in the trash.</summary>
    private static void RemoveEmptyParents(string trashed)
    {
        var empty = new List<string>();
        for (var current = Path.GetDirectoryName(trashed); current is not null; current = Path.GetDirectoryName(current))
        {
            empty.Insert(0, current);
            if (FileFilter.IsTrash(Path.GetFileName(current)))
            {
                RemoveEmpty(empty);
                return;
            }
        }
    }

    private static void RemoveEmpty(List<string> folders)
    {
        try
        {
            TargetFolder.Remove(folders);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An empty folder does no harm.
        }
    }
}
