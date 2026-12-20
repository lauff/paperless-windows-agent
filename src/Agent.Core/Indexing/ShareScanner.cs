using System.IO.Enumeration;
using PaperlessAgent.Core.Paths;
using PaperlessAgent.Core.Platform;

namespace PaperlessAgent.Core.Indexing;

/// <summary>A share as the indexer sees it.</summary>
public sealed record IndexedShare(string ShareId, string Root)
{
    /// <summary>Path keys are case-insensitive (Windows file systems).</summary>
    public bool CaseInsensitive { get; init; } = OperatingSystem.IsWindows();

    public string FullRoot { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Root));
}

/// <summary>Which files the indexer skips.</summary>
public sealed record ScanOptions
{
    /// <summary>Skip OneDrive-style placeholders so scanning never triggers downloads.</summary>
    public bool SkipCloudPlaceholders { get; init; } = true;

    /// <summary>Skip files and folders marked hidden or system.</summary>
    public bool SkipHiddenAndSystem { get; init; } = true;
}

/// <summary>Counts of one reconcile run.</summary>
public sealed record ScanResult(int Created, int Modified, int Moved, int Deleted, int Unchanged)
{
    public int TotalChanges => Created + Modified + Moved + Deleted;
}

/// <summary>
/// Reconciles the index with the disk, for a whole share (start scan, watcher overflow) or for
/// a set of paths reported by the watcher. Detects moves by stable file id; a different file id
/// at the same path (safe save: write temp file, replace original) is reported as modified.
/// Only reads directory metadata; never opens file contents.
/// </summary>
public sealed class ShareScanner
{
    /// <summary>Prefix of temp files the upload handler creates in the upload target.</summary>
    public const string UploadTempPrefix = ".paperless-upload-";

    // FILE_ATTRIBUTE_RECALL_ON_OPEN and FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS.
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    private readonly IndexDatabase _index;
    private readonly IFileIdentityProvider _identity;
    private readonly ScanOptions _options;

    public ShareScanner(IndexDatabase index, IFileIdentityProvider identity, ScanOptions? options = null)
    {
        _index = index;
        _identity = identity;
        _options = options ?? new ScanOptions();
    }

    /// <summary>Full reconcile of a share.</summary>
    public ScanResult ScanShare(IndexedShare share, CancellationToken cancellationToken = default) =>
        Reconcile(share, ["/"], cancellationToken);

    /// <summary>Reconciles the given native paths (files or folders, existing or gone).</summary>
    public ScanResult ScanPaths(IndexedShare share, IEnumerable<string> nativePaths, CancellationToken cancellationToken = default)
    {
        var scopes = new List<string>();
        foreach (var native in nativePaths)
        {
            var full = Path.GetFullPath(native);
            if (!IsInsideRoot(share, full))
            {
                continue;
            }

            scopes.Add(SharePath.ToProtocol(share.FullRoot, full));
        }

        return scopes.Count == 0 ? new ScanResult(0, 0, 0, 0, 0) : Reconcile(share, scopes, cancellationToken);
    }

    private ScanResult Reconcile(IndexedShare share, IReadOnlyCollection<string> scopePaths, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(share.FullRoot))
        {
            // Unplugged drive or unreachable network share: never infer deletions from that.
            throw new ShareUnavailableException(share.ShareId, share.FullRoot);
        }

        _index.EnsureShare(share.ShareId);
        var scopes = ReduceScopes(share, scopePaths);

        var onDisk = new Dictionary<string, DiskEntry>(StringComparer.Ordinal);
        var inIndex = new Dictionary<string, IndexedFile>(StringComparer.Ordinal);
        foreach (var scope in scopes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var (key, file) in _index.GetFilesUnder(share.ShareId, SharePath.Key(scope, share.CaseInsensitive)))
            {
                inIndex[key] = file;
            }

            foreach (var entry in EnumerateDisk(share, scope, cancellationToken))
            {
                onDisk[entry.Key] = entry;
            }
        }

        var mutations = new List<IndexMutation>();
        var created = new List<IndexedFile>();
        var unchanged = 0;

        foreach (var (key, entry) in onDisk)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (inIndex.Remove(key, out var old))
            {
                var sameMetadata = entry.Size == old.Size && entry.ModifiedTicks == old.ModifiedTicks
                    && entry.CreatedTicks == old.CreatedTicks;
                var fileId = sameMetadata && old.FileId is not null ? old.FileId : GetFileId(share, entry);
                var current = ToIndexed(share, entry, fileId);
                if (!current.ContentMayDiffer(old))
                {
                    current = current with { Sha256 = old.Sha256, QuickXorHash = old.QuickXorHash };
                }

                if (current.Path != old.Path)
                {
                    mutations.Add(new IndexMutation.Moved(old, current));
                }
                else if (current.ContentMayDiffer(old) || current.FileId != old.FileId || current.ReadOnly != old.ReadOnly
                         || current.CreatedTicks != old.CreatedTicks)
                {
                    mutations.Add(new IndexMutation.Modified(current));
                }
                else
                {
                    unchanged++;
                }
            }
            else
            {
                created.Add(ToIndexed(share, entry, GetFileId(share, entry)));
            }
        }

        // Remaining index entries are gone from their path: moved (same file id) or deleted.
        var missingById = new Dictionary<string, IndexedFile>(StringComparer.Ordinal);
        foreach (var old in inIndex.Values)
        {
            if (old.FileId is not null)
            {
                missingById.TryAdd(old.FileId, old);
            }
        }

        // Moves whose source lies outside the scanned scopes (e.g. a single new path reported).
        var counts = new int[4];
        foreach (var file in created.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (file.FileId is not null && missingById.Remove(file.FileId, out var old))
            {
                inIndex.Remove(old.Key);
                var moved = file.ContentMayDiffer(old) ? file : file with { Sha256 = old.Sha256, QuickXorHash = old.QuickXorHash };
                mutations.Add(new IndexMutation.Moved(old, moved));
            }
            else
            {
                mutations.Add(new IndexMutation.Created(file));
            }
        }

        foreach (var old in inIndex.Values.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            mutations.Add(new IndexMutation.Deleted(old));
        }

        foreach (var m in mutations)
        {
            counts[m switch
            {
                IndexMutation.Created => 0,
                IndexMutation.Modified => 1,
                IndexMutation.Moved => 2,
                _ => 3,
            }]++;
        }

        _index.Apply(share.ShareId, mutations);
        return new ScanResult(counts[0], counts[1], counts[2], counts[3], unchanged);
    }

    /// <summary>Drops scopes that lie below another scope; "/" covers everything.</summary>
    private static List<string> ReduceScopes(IndexedShare share, IReadOnlyCollection<string> scopes)
    {
        var byKey = scopes
            .Select(s => (Path: s, Key: SharePath.Key(s, share.CaseInsensitive)))
            .DistinctBy(s => s.Key)
            .OrderBy(s => s.Key.Length)
            .ToList();
        var result = new List<(string Path, string Key)>();
        foreach (var scope in byKey)
        {
            if (!result.Any(r => SharePath.IsAtOrBelow(scope.Key, r.Key)))
            {
                result.Add(scope);
            }
        }

        return result.Select(r => r.Path).ToList();
    }

    private IEnumerable<DiskEntry> EnumerateDisk(IndexedShare share, string scope, CancellationToken cancellationToken)
    {
        var native = scope == "/"
            ? share.FullRoot
            : Path.Combine([share.FullRoot, .. scope.TrimStart('/').Split('/')]);

        if (scope != "/" && !AncestorsAllowed(share, native))
        {
            yield break;
        }

        if (File.Exists(native))
        {
            var info = new FileInfo(native);
            if (IncludeFile(info.Name, info.Attributes))
            {
                yield return new DiskEntry(
                    SharePath.Key(SharePath.ToProtocol(share.FullRoot, info.FullName), share.CaseInsensitive),
                    SharePath.ToProtocol(share.FullRoot, info.FullName),
                    info.FullName,
                    info.Length,
                    info.LastWriteTimeUtc.Ticks,
                    info.CreationTimeUtc.Ticks,
                    (info.Attributes & FileAttributes.ReadOnly) != 0);
            }

            yield break;
        }

        if (!Directory.Exists(native))
        {
            yield break;
        }

        if (scope != "/" && !IncludeDirectory(new DirectoryInfo(native).Attributes))
        {
            yield break;
        }

        var enumeration = new FileSystemEnumerable<DiskEntry?>(
            native,
            (ref FileSystemEntry e) =>
            {
                if (e.IsDirectory || !IncludeFile(e.FileName, e.Attributes))
                {
                    return null;
                }

                var full = e.ToFullPath();
                var protocol = SharePath.ToProtocol(share.FullRoot, full);
                return new DiskEntry(
                    SharePath.Key(protocol, share.CaseInsensitive),
                    protocol,
                    full,
                    e.Length,
                    e.LastWriteTimeUtc.UtcDateTime.Ticks,
                    e.CreationTimeUtc.UtcDateTime.Ticks,
                    (e.Attributes & FileAttributes.ReadOnly) != 0);
            },
            new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = 0,
                ReturnSpecialDirectories = false,
            })
        {
            ShouldRecursePredicate = (ref FileSystemEntry e) => IncludeDirectory(e.Attributes),
        };

        foreach (var entry in enumeration)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is not null)
            {
                yield return entry;
            }
        }
    }

    private bool AncestorsAllowed(IndexedShare share, string native)
    {
        var parent = Path.GetDirectoryName(native);
        var comparison = share.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        while (parent is not null && parent.Length > share.FullRoot.Length
               && parent.StartsWith(share.FullRoot, comparison))
        {
            if (!Directory.Exists(parent) || !IncludeDirectory(new DirectoryInfo(parent).Attributes))
            {
                return false;
            }

            parent = Path.GetDirectoryName(parent);
        }

        return true;
    }

    private bool IncludeDirectory(FileAttributes attributes)
    {
        // Never follow reparse points (symlinks, junctions): they may lead out of the share.
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            return false;
        }

        return !_options.SkipHiddenAndSystem || (attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0;
    }

    private bool IncludeFile(ReadOnlySpan<char> name, FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
        {
            return false;
        }

        if (_options.SkipHiddenAndSystem && (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
        {
            return false;
        }

        if (_options.SkipCloudPlaceholders
            && (attributes & (FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess)) != 0)
        {
            return false;
        }

        return !name.StartsWith(UploadTempPrefix, StringComparison.Ordinal);
    }

    private static bool IsInsideRoot(IndexedShare share, string full)
    {
        var comparison = share.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(full, share.FullRoot, comparison)
               || full.StartsWith(share.FullRoot + Path.DirectorySeparatorChar, comparison);
    }

    private string? GetFileId(IndexedShare share, DiskEntry entry) => _identity.GetFileId(entry.FullPath);

    private static IndexedFile ToIndexed(IndexedShare share, DiskEntry e, string? fileId) => new()
    {
        ShareId = share.ShareId,
        Key = e.Key,
        Path = e.Path,
        FileId = fileId,
        Size = e.Size,
        ModifiedTicks = e.ModifiedTicks,
        CreatedTicks = e.CreatedTicks,
        ReadOnly = e.ReadOnly,
    };

    private sealed record DiskEntry(
        string Key, string Path, string FullPath, long Size, long ModifiedTicks, long CreatedTicks, bool ReadOnly);
}

/// <summary>The share root does not exist or cannot be reached.</summary>
public sealed class ShareUnavailableException : IOException
{
    public ShareUnavailableException(string shareId, string root)
        : base($"Share '{shareId}' is not available at '{root}'.")
    {
        ShareId = shareId;
    }

    public string ShareId { get; }
}
