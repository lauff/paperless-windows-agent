using PaperlessAgent.Core.Indexing;
using PaperlessAgent.Core.Paths;

namespace PaperlessAgent.Core.Handlers;

/// <summary>Resolving, creating and tidying up the folder a file is created in or moved to.</summary>
internal static class TargetFolder
{
    /// <summary>
    /// Resolves a protocol folder below <paramref name="root"/>. Returns null if it leaves the root
    /// (traversal, ADS, device names, a file or a reparse point on the way), leads into the trash or, with
    /// <paramref name="options"/>, if the agent would not index files in it.
    /// </summary>
    public static string? Resolve(string root, string? folder, out bool invalid, ScanOptions? options = null)
    {
        invalid = false;
        if (string.IsNullOrEmpty(folder) || SharePath.Normalize(folder) == "/")
        {
            return root;
        }

        var rejection = SharePath.TryResolve(root, folder, out var native);
        if (rejection is PathRejection.NotRooted or PathRejection.Empty)
        {
            invalid = true;
            return null;
        }

        if (rejection != PathRejection.None)
        {
            return null;
        }

        for (var current = native; current.Length > root.Length; current = Path.GetDirectoryName(current)!)
        {
            if (FileFilter.IsTrash(Path.GetFileName(current)) || File.Exists(current))
            {
                return null; // the trash, or a file where a folder is expected
            }

            if (Directory.Exists(current))
            {
                var attributes = new DirectoryInfo(current).Attributes;
                if ((attributes & FileAttributes.ReparsePoint) != 0
                    || (options is not null && !FileFilter.IncludeDirectory(Path.GetFileName(current), attributes, options)))
                {
                    return null;
                }
            }
        }

        return native;
    }

    /// <summary>Creates missing folders below the root and records them for <see cref="Remove"/>.</summary>
    public static void Create(string root, string folder, List<string> created)
    {
        var missing = new Stack<string>();
        for (var current = folder; current.Length > root.Length && !Directory.Exists(current); current = Path.GetDirectoryName(current)!)
        {
            missing.Push(current);
        }

        while (missing.Count > 0)
        {
            var dir = missing.Pop();
            Directory.CreateDirectory(dir);
            created.Add(dir);
        }
    }

    /// <summary>Removes the folders created before, if they are still empty.</summary>
    public static void Remove(List<string> created)
    {
        for (var i = created.Count - 1; i >= 0; i--)
        {
            if (Directory.Exists(created[i]) && !Directory.EnumerateFileSystemEntries(created[i]).Any())
            {
                Directory.Delete(created[i]);
            }
        }
    }
}
