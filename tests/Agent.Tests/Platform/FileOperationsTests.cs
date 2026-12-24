using System.Runtime.Versioning;
using PaperlessAgent.Core.Platform;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Platform;

/// <summary>#41: the operations that change an existing file, against the real file system.</summary>
public sealed class FileOperationsTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly IFileOperations _files = FileOperations.ForCurrentOs();
    private readonly IFileIdentityProvider _identity = FileIdentityProviders.ForCurrentOs();

    public void Dispose() => _dir.Dispose();

    private string Write(string name, string content = "content")
    {
        var path = _dir.Combine(name);
        File.WriteAllText(path, content);
        return path;
    }

    private ExpectedFile Describe(string path)
    {
        var info = new FileInfo(path);
        return new ExpectedFile(_identity.GetFileId(path), info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
    }

    private static void AssertFails(FileOperationError error, Action action) =>
        Assert.Equal(error, Assert.Throws<FileOperationException>(action).Error);

    private void AssertRecycleFails(FileOperationError error, string path, ExpectedFile expected)
    {
        if (_files.HasRecycleBin(path))
        {
            AssertFails(error, () => _files.TryRecycle(path, expected));
        }
        else
        {
            Assert.False(_files.TryRecycle(path, expected));
        }
    }

    [Fact]
    public void MoveKeepsIdTimeAndContent()
    {
        var source = Write("a.pdf");
        File.SetLastWriteTimeUtc(source, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        var expected = Describe(source);
        Directory.CreateDirectory(_dir.Combine("sub"));
        var target = Path.Combine(_dir.Combine("sub"), "Rechnung für März.pdf");

        _files.Move(source, target, expected);

        Assert.False(File.Exists(source));
        Assert.Equal(expected, Describe(target));
        Assert.Equal("content", File.ReadAllText(target));
    }

    [Fact]
    public void OnlyTheCaseOfANameCanChange()
    {
        var source = Write("invoice.pdf");

        _files.Move(source, _dir.Combine("Invoice.PDF"), Describe(source));

        Assert.Equal("Invoice.PDF", Path.GetFileName(Assert.Single(Directory.GetFiles(_dir.Path))));
    }

    [Fact]
    public void MovingToTheSamePathIsNoError()
    {
        var source = Write("a.pdf");
        _files.Move(source, source, Describe(source));
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void LongPathsWork()
    {
        var folder = _dir.Path;
        while (folder.Length < 300)
        {
            folder = Path.Combine(folder, new string('d', 60));
        }

        Directory.CreateDirectory(folder);
        var source = Write("a.pdf");
        var expected = Describe(source);
        var target = Path.Combine(folder, "a.pdf");

        _files.Move(source, target, expected);
        Assert.True(File.Exists(target));
        _files.Move(target, source, expected);
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void AnExistingFileOrFolderIsNeverReplaced()
    {
        var source = Write("a.pdf");
        var taken = Write("b.pdf", "other");
        Directory.CreateDirectory(_dir.Combine("folder"));

        AssertFails(FileOperationError.NameTaken, () => _files.Move(source, taken, Describe(source)));
        AssertFails(FileOperationError.NameTaken, () => _files.Move(source, _dir.Combine("folder"), Describe(source)));

        Assert.Equal("content", File.ReadAllText(source));
        Assert.Equal("other", File.ReadAllText(taken));
    }

    [Fact]
    public void AChangedFileIsLeftAlone()
    {
        var source = Write("a.pdf");
        var expected = Describe(source);
        File.WriteAllText(source, "content, edited");

        AssertFails(FileOperationError.Changed, () => _files.Move(source, _dir.Combine("b.pdf"), expected));
        AssertRecycleFails(FileOperationError.Changed, source, expected);
        AssertFails(FileOperationError.Changed, () => _files.Delete(source, expected));

        // Same size, other time.
        AssertFails(FileOperationError.Changed, () => _files.Move(source, _dir.Combine("b.pdf"), Describe(source) with { Modified = DateTimeOffset.UnixEpoch }));
        Assert.Equal("content, edited", File.ReadAllText(source));
    }

    [Fact]
    public void AnotherFileInTheSamePlaceIsLeftAlone()
    {
        var source = Write("a.pdf");
        var expected = Describe(source);
        File.Move(source, _dir.Combine("moved by hand.pdf"));
        Write("a.pdf");
        File.SetLastWriteTimeUtc(source, expected.Modified.UtcDateTime);

        AssertFails(FileOperationError.NotFound, () => _files.Move(source, _dir.Combine("b.pdf"), expected));
        AssertRecycleFails(FileOperationError.NotFound, source, expected);
        AssertFails(FileOperationError.NotFound, () => _files.Delete(source, expected));
        Assert.Equal(2, Directory.GetFiles(_dir.Path).Length);
    }

    [Fact]
    public void AMissingFileIsReported()
    {
        var source = Write("a.pdf");
        var expected = Describe(source);
        File.Delete(source);

        AssertFails(FileOperationError.NotFound, () => _files.Move(source, _dir.Combine("b.pdf"), expected));
        AssertRecycleFails(FileOperationError.NotFound, source, expected);
        AssertFails(FileOperationError.NotFound, () => _files.Delete(source, expected));
    }

    [Fact]
    public void WithoutAnIdSizeAndTimeDecide()
    {
        var source = Write("a.pdf");
        _files.Move(source, _dir.Combine("b.pdf"), Describe(source) with { FileId = null });
        Assert.True(File.Exists(_dir.Combine("b.pdf")));
    }

    [Fact]
    public void TheTimeIsComparedInMicroseconds()
    {
        var source = Write("a.pdf");
        var time = new DateTime(2024, 3, 1, 10, 22, 31, DateTimeKind.Utc).AddTicks(1_234_567);
        File.SetLastWriteTimeUtc(source, time);
        var expected = Describe(source) with { Modified = new DateTimeOffset(time.AddTicks(-7)) };

        _files.Move(source, _dir.Combine("b.pdf"), expected);
        AssertFails(FileOperationError.Changed, () => _files.Move(_dir.Combine("b.pdf"), source, expected with { Modified = expected.Modified.AddMicroseconds(1) }));
    }

    [Fact]
    public void DeleteForGoodRemovesTheFile()
    {
        var source = Write("a.pdf");
        _files.Delete(source, Describe(source));
        Assert.False(File.Exists(source));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void DeletePutsTheFileIntoTheRecycleBin()
    {
        Assert.True(_files.HasRecycleBin(_dir.Path), "The test needs a local drive.");
        var source = Write($"recycle-{Guid.NewGuid():N}.pdf");
        var connected = _dir.Combine(Path.GetFileNameWithoutExtension(source) + "_files");
        Directory.CreateDirectory(connected);
        var expected = Describe(source);

        Assert.True(_files.TryRecycle(source, expected));

        Assert.False(File.Exists(source));
        Assert.True(Directory.Exists(connected));
        // $Recycle.Bin\<SID>\$R….pdf is the same file.
        var bin = Path.Combine(Path.GetPathRoot(_dir.Path)!, "$Recycle.Bin", System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value);
        Assert.Contains(Directory.GetFiles(bin, "$R*"), f => _identity.GetFileId(f) == expected.FileId);

        var recycled = _files.FindRecycled(_dir.Path, expected);
        Assert.NotNull(recycled);
        Assert.Equal(source, recycled.OriginalPath, ignoreCase: true);
        Assert.Null(_files.FindRecycled(_dir.Path, expected with { FileId = expected.FileId + "0" }));
        Assert.Null(_files.FindRecycled(_dir.Path, expected with { FileId = null }));

        // Restoring replaces nothing and leaves nothing in the bin.
        var taken = Write("taken.pdf", "by hand");
        AssertFails(FileOperationError.NameTaken, () => _files.Restore(recycled, taken, expected));
        Assert.Equal("by hand", File.ReadAllText(taken));
        _files.Restore(recycled, source, expected);
        Assert.Equal("content", File.ReadAllText(source));
        Assert.Equal(expected, Describe(source));
        Assert.False(File.Exists(recycled.Path));
        Assert.False(File.Exists(recycled.Record));
        Assert.Null(_files.FindRecycled(_dir.Path, expected));
    }

    [WindowsTheory]
    [SupportedOSPlatform("windows")]
    [InlineData(FileAccess.Read, FileShare.Read)]
    [InlineData(FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete)]
    [InlineData(FileAccess.Read, FileShare.None)]
    public void AFileThatIsOpenElsewhereIsLocked(FileAccess access, FileShare share)
    {
        var source = Write("a.pdf");
        var expected = Describe(source);
        using (new FileStream(source, FileMode.Open, access, share))
        {
            AssertFails(FileOperationError.Locked, () => _files.Move(source, _dir.Combine("b.pdf"), expected));
            AssertFails(FileOperationError.Locked, () => _files.TryRecycle(source, expected));
        }

        Assert.True(File.Exists(source));
        _files.Move(source, _dir.Combine("b.pdf"), expected);
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void AReaderThatSharesEverythingDoesNotBlock()
    {
        // This is how the agent itself reads (hashing, downloads).
        var source = Write("a.pdf");
        using var reader = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        _files.Move(source, _dir.Combine("b.pdf"), Describe(source));
        Assert.True(File.Exists(_dir.Combine("b.pdf")));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void AReadOnlyFileCanBeMovedButIsNotDeletedForGood()
    {
        var source = Write("a.pdf");
        File.SetAttributes(source, FileAttributes.ReadOnly);
        var target = _dir.Combine("b.pdf");
        _files.Move(source, target, Describe(source));

        AssertFails(FileOperationError.AccessDenied, () => _files.Delete(target, Describe(target)));
        File.SetAttributes(target, FileAttributes.Normal);
    }

    [WindowsTheory]
    [SupportedOSPlatform("windows")]
    [InlineData(17, FileOperationError.OtherVolume)]
    [InlineData(32, FileOperationError.Locked)]
    [InlineData(183, FileOperationError.NameTaken)]
    [InlineData(206, FileOperationError.Refused)]
    [InlineData(59, FileOperationError.Temporary)]
    public void WindowsErrorsAreTranslated(int code, FileOperationError error) =>
        Assert.Equal(error, WindowsFileOperations.Error(code).Error);

    [WindowsTheory]
    [SupportedOSPlatform("windows")]
    [InlineData(@"D:\a\b.pdf", @"\\?\D:\a\b.pdf")]
    [InlineData(@"\\nas\scans\b.pdf", @"\\?\UNC\nas\scans\b.pdf")]
    [InlineData(@"\\?\D:\a", @"\\?\D:\a")]
    public void LongPathPrefix(string path, string expected) => Assert.Equal(expected, WindowsFileOperations.ExtendedPath(path));

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void NetworkPathsHaveNoRecycleBin() => Assert.False(_files.HasRecycleBin(@"\\nas\scans\b.pdf"));
}
