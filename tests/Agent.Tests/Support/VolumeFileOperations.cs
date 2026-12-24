using PaperlessAgent.Core.Platform;

namespace PaperlessAgent.Tests.Support;

/// <summary>
/// The real file operations with a simulated drive layout: a recycle bin that keeps files or not,
/// and a folder that counts as another volume.
/// </summary>
internal sealed class VolumeFileOperations(string? otherVolume = null, string? recycleBin = null) : IFileOperations
{
    private readonly IFileOperations _real = FileOperations.ForCurrentOs();
    private readonly List<RecycledFile> _recycled = [];

    /// <summary>False: the bin exists, but the files are too large for it.</summary>
    public bool Keeps { get; set; } = true;

    /// <summary>Runs before a file is deleted for good.</summary>
    public Action<string>? BeforeDelete { get; set; }

    public void Move(string source, string target, ExpectedFile expected)
    {
        if (IsOther(source) != IsOther(target))
        {
            throw new FileOperationException(FileOperationError.OtherVolume, "test");
        }

        _real.Move(source, target, expected);
    }

    public bool HasRecycleBin(string path) => recycleBin is not null;

    public bool TryRecycle(string path, ExpectedFile expected)
    {
        if (recycleBin is null || !Keeps)
        {
            return false;
        }

        Directory.CreateDirectory(recycleBin);
        var target = Path.Combine(recycleBin, "$R" + _recycled.Count);
        _real.Move(path, target, expected);
        _recycled.Add(new RecycledFile(target, path, string.Empty));
        return true;
    }

    public void Delete(string path, ExpectedFile expected)
    {
        BeforeDelete?.Invoke(path);
        _real.Delete(path, expected);
    }

    public RecycledFile? FindRecycled(string folder, ExpectedFile expected) =>
        _recycled.FirstOrDefault(r => File.Exists(r.Path) && FileIdentityProviders.ForCurrentOs().GetFileId(r.Path) == expected.FileId);

    public void Restore(RecycledFile recycled, string target, ExpectedFile expected) => _real.Move(recycled.Path, target, expected);

    private bool IsOther(string path) => otherVolume is not null && path.StartsWith(otherVolume, StringComparison.OrdinalIgnoreCase);
}
