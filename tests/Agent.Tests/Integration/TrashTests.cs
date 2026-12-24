using System.Text.Json;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.MockServer;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Integration;

/// <summary>#44: files of deleted documents, the trash folder, restoring and purging.</summary>
public sealed class TrashTests
{
    private const string TrashPath = "/.paperless-trash Documents (docs)/In/a.pdf";

    private enum Drive
    {
        NoBin,
        Bin,
        BinTooSmall,
    }

    private sealed record Setup(EngineFixture F, MockAgentConnection C, VolumeFileOperations Files, string Trash) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => F.DisposeAsync();

        public string InTrash(string path) => Path.Combine([Trash, .. path.TrimStart('/').Split('/')]);

        public async Task<Item> StatAsync(string path) =>
            (await C.StatAsync(F.ShareId, path)).Body.Deserialize(ProtocolJsonContext.Default.StatResultBody)!.Item!;

        public Task<Envelope> RestoreAsync(DeleteResultBody trashed, string folder = "/In", string name = "a.pdf") =>
            C.RestoreAsync(new RestoreRequest { ShareId = F.ShareId, TrashPath = trashed.TrashPath, FileId = trashed.FileId, Size = trashed.Size, Modified = trashed.Modified, Folder = folder, Name = name });

        public Task<Envelope> PurgeAsync(DeleteResultBody trashed) =>
            C.PurgeAsync(new PurgeRequest { ShareId = F.ShareId, TrashPath = trashed.TrashPath, FileId = trashed.FileId, Size = trashed.Size, Modified = trashed.Modified });
    }

    private static async Task<Setup> StartAsync(Drive drive = Drive.NoBin, bool otherVolume = false, bool trash = true, ShareMode mode = ShareMode.MoveRenameDelete)
    {
        VolumeFileOperations files = null!;
        string folder = null!;
        var f = await EngineFixture.StartAsync(
            beforeStart: fx =>
            {
                fx.Write("/In/a.pdf", "Invoice");
                File.SetLastWriteTimeUtc(fx.Native("/In/a.pdf"), new DateTime(2024, 3, 1, 10, 22, 31, DateTimeKind.Utc));
                fx.Write("/In/copy.pdf", "Invoice");
                folder = Path.Combine(fx.DataDirectory, "Trash");
                files = new VolumeFileOperations(otherVolume ? folder : null, drive == Drive.NoBin ? null : Path.Combine(fx.DataDirectory, "bin")) { Keeps = drive != Drive.BinTooSmall };
            },
            configureEngine: o => o with { FileOperations = files });
        await f.Engine.SetModeAsync(f.ShareId, mode);
        if (trash)
        {
            Assert.Equal(TrashFolderProblem.None, await f.Engine.SetTrashFolderAsync(folder));
        }

        return new Setup(f, await f.ConnectedAsync(), files, folder);
    }

    private static string? Code(Envelope message) =>
        message.Type == MessageType.Error ? message.Body.Deserialize(ProtocolJsonContext.Default.ErrorBody)!.Code : null;

    private static DeleteResultBody Result(Envelope message)
    {
        Assert.Null(Code(message));
        return message.Body.Deserialize(ProtocolJsonContext.Default.DeleteResultBody)!;
    }

    private static string[] Files(string root) =>
        Directory.Exists(root) ? Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray() : [];

    [Theory]
    [InlineData(ShareMode.ReadOnly)]
    [InlineData(ShareMode.UploadOnly)]
    [InlineData(ShareMode.MoveRename)]
    public async Task OnlyTheHighestModeDeletesDocuments(ShareMode mode)
    {
        await using var s = await StartAsync(mode: mode);

        Assert.Equal(ErrorCode.ModeNotAllowed, Code(await s.C.DeleteAsync(s.F.ShareId, await s.StatAsync("/In/a.pdf"), DeleteReason.Document)));

        Assert.True(File.Exists(s.F.Native("/In/a.pdf")));
        Assert.Empty(Files(s.Trash));
    }

    [Theory]
    [InlineData("Bin", true, DeleteReason.Document, "recycle_bin")]
    [InlineData("Bin", false, DeleteReason.Document, "recycle_bin")]
    [InlineData("BinTooSmall", true, DeleteReason.Document, "trash_folder")]
    [InlineData("BinTooSmall", false, DeleteReason.Document, null)]
    [InlineData("NoBin", true, DeleteReason.Document, "trash_folder")]
    [InlineData("NoBin", false, DeleteReason.Document, "deleted")]
    [InlineData("NoBin", true, DeleteReason.Identical, "trash_folder")]
    [InlineData("BinTooSmall", false, DeleteReason.Identical, "deleted")]
    [InlineData("NoBin", true, DeleteReason.Moved, "deleted")]
    [InlineData("Bin", true, DeleteReason.Moved, "recycle_bin")]
    public async Task WhereADeletedFileGoes(string drive, bool trash, string reason, string? location)
    {
        await using var s = await StartAsync(Enum.Parse<Drive>(drive), trash: trash);

        var reply = await s.C.DeleteAsync(s.F.ShareId, await s.StatAsync("/In/a.pdf"), reason);

        if (location is null)
        {
            Assert.Equal(ErrorCode.Refused, Code(reply));
            Assert.True(File.Exists(s.F.Native("/In/a.pdf")));
        }
        else
        {
            Assert.Equal(location, Result(reply).Location);
            Assert.False(File.Exists(s.F.Native("/In/a.pdf")));
        }

        Assert.Equal(location == DeleteResultBody.TrashFolder ? [s.InTrash(TrashPath)] : [], Files(s.Trash));
        Assert.True(File.Exists(s.F.Native("/In/copy.pdf")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileGoesToTheTrashFolderAndBack(bool otherVolume)
    {
        await using var s = await StartAsync(otherVolume: otherVolume);
        var item = await s.StatAsync("/In/a.pdf");

        var trashed = Result(await s.C.DeleteAsync(s.F.ShareId, item, DeleteReason.Document));

        Assert.Equal((TrashPath, item.Size, item.Modified), (trashed.TrashPath, trashed.Size, trashed.Modified));
        Assert.Equal(!otherVolume, trashed.FileId == item.FileId);
        Assert.Equal("Invoice", File.ReadAllText(s.InTrash(TrashPath)));
        Assert.Equivalent(trashed, Result(await s.C.FindDeletedAsync(s.F.ShareId, item)));

        var reply = await s.RestoreAsync(trashed, "/New/Deeper", "b.pdf");

        Assert.Null(Code(reply));
        var restored = reply.Body.Deserialize(ProtocolJsonContext.Default.MoveResultBody)!;
        Assert.Equal(("/New/Deeper/b.pdf", item.Size, item.Modified), (restored.Path, restored.Item.Size, restored.Item.Modified));
        Assert.Equal("Invoice", File.ReadAllText(s.F.Native(restored.Path)));
        Assert.Empty(Directory.GetFileSystemEntries(s.Trash));
        Assert.Null(Result(await s.C.FindDeletedAsync(s.F.ShareId, item)).Location);
        Assert.Equal(ErrorCode.NotFound, Code(await s.RestoreAsync(trashed)));
    }

    [Fact]
    public async Task AFileInTheRecycleBinIsFoundAndRestored()
    {
        await using var s = await StartAsync(Drive.Bin);
        var item = await s.StatAsync("/In/a.pdf");
        Assert.Null(Result(await s.C.FindDeletedAsync(s.F.ShareId, item)).Location);
        Result(await s.C.DeleteAsync(s.F.ShareId, item, DeleteReason.Document));
        Assert.Equal(DeleteResultBody.RecycleBin, Result(await s.C.FindDeletedAsync(s.F.ShareId, item)).Location);

        var inBin = new DeleteResultBody { Location = DeleteResultBody.RecycleBin, FileId = item.FileId, Size = item.Size, Modified = item.Modified };
        Assert.Equal(ErrorCode.NameTaken, Code(await s.RestoreAsync(inBin, "/In", "copy.pdf")));
        Assert.Null(Code(await s.RestoreAsync(inBin)));

        Assert.Equivalent(item with { Sha256 = null, QuickXorHash = null }, (await s.StatAsync("/In/a.pdf")) with { Sha256 = null, QuickXorHash = null });
    }

    [Fact]
    public async Task FilesOfAnotherFolderAreNotRestoredOrPurged()
    {
        await using var s = await StartAsync();
        var second = Path.Combine(s.F.DataDirectory, "Second");
        Directory.CreateDirectory(second);
        await s.F.Engine.SetSharesAsync([.. s.F.Engine.Settings.Shares, new ShareSettings { ShareId = "s-second", Name = "Second", Path = second, Mode = ShareMode.MoveRenameDelete }]);
        await EngineFixture.WaitUntilAsync(() => s.F.Engine.GetServableShare("s-second") is not null);
        var trashed = Result(await s.C.DeleteAsync(s.F.ShareId, await s.StatAsync("/In/a.pdf"), DeleteReason.Document));

        Assert.Equal(ErrorCode.Refused, Code(await s.C.RestoreAsync(new RestoreRequest { ShareId = "s-second", TrashPath = trashed.TrashPath, FileId = trashed.FileId, Size = trashed.Size, Modified = trashed.Modified, Folder = "/", Name = "a.pdf" })));
        Assert.Equal(ErrorCode.Refused, Code(await s.C.PurgeAsync(new PurgeRequest { ShareId = "s-second", TrashPath = trashed.TrashPath, FileId = trashed.FileId, Size = trashed.Size, Modified = trashed.Modified })));

        Assert.Equal([s.InTrash(TrashPath)], Files(s.Trash));
    }

    [Fact]
    public async Task RestoringReplacesNothingAndNeedsTheMode()
    {
        await using var s = await StartAsync();
        var trashed = Result(await s.C.DeleteAsync(s.F.ShareId, await s.StatAsync("/In/a.pdf"), DeleteReason.Document));
        s.F.Write("/In/a.pdf", "by hand");

        Assert.Equal(ErrorCode.NameTaken, Code(await s.RestoreAsync(trashed)));
        Assert.Equal(ErrorCode.Refused, Code(await s.RestoreAsync(trashed, "/..")));
        await s.F.Engine.SetModeAsync(s.F.ShareId, ShareMode.UploadOnly);
        Assert.Equal(ErrorCode.ModeNotAllowed, Code(await s.RestoreAsync(trashed, name: "b.pdf")));
        Assert.Equal(ErrorCode.ModeNotAllowed, Code(await s.PurgeAsync(trashed)));

        Assert.Equal("by hand", File.ReadAllText(s.F.Native("/In/a.pdf")));
        Assert.Equal("Invoice", File.ReadAllText(s.InTrash(TrashPath)));
    }

    [Fact]
    public async Task PurgeOnlyDeletesTheUnchangedFileInTheTrashFolder()
    {
        await using var s = await StartAsync();
        var trashed = Result(await s.C.DeleteAsync(s.F.ShareId, await s.StatAsync("/In/a.pdf"), DeleteReason.Document));
        var own = Path.Combine(s.Trash, "own.pdf");
        File.WriteAllText(own, "Invoice");

        foreach (var path in new[] { "/own.pdf", "/../Documents/In/copy.pdf", "/.paperless-trash Documents (docs)", "own.pdf" })
        {
            Assert.Equal(ErrorCode.Refused, Code(await s.PurgeAsync(trashed with { TrashPath = path })));
        }

        Assert.Equal(ErrorCode.InvalidRequest, Code(await s.PurgeAsync(trashed with { TrashPath = null })));
        Assert.Equal(ErrorCode.Changed, Code(await s.PurgeAsync(trashed with { Size = 1 })));
        Assert.True(File.Exists(s.InTrash(TrashPath)));

        Assert.Null(Code(await s.PurgeAsync(trashed)));

        Assert.Equal([own], Directory.GetFileSystemEntries(s.Trash));
        Assert.Equal(ErrorCode.NotFound, Code(await s.PurgeAsync(trashed)));
    }

    [Fact]
    public async Task TakenNamesInTheTrashFolderAreNumbered()
    {
        await using var s = await StartAsync();
        var first = Result(await s.C.DeleteAsync(s.F.ShareId, await s.StatAsync("/In/a.pdf"), DeleteReason.Document));
        s.F.Write("/In/a.pdf", "Second invoice");
        var item = await s.StatAsync("/In/a.pdf");

        var second = Result(await s.C.DeleteAsync(s.F.ShareId, item, DeleteReason.Document));

        Assert.Equal(TrashPath.Replace("a.pdf", "a (PPL-1).pdf", StringComparison.Ordinal), second.TrashPath);
        Assert.Equal(second.TrashPath, Result(await s.C.FindDeletedAsync(s.F.ShareId, item)).TrashPath);
        Assert.Equal("Invoice", File.ReadAllText(s.InTrash(first.TrashPath!)));
        Assert.Equal("Second invoice", File.ReadAllText(s.InTrash(second.TrashPath!)));
    }

    [Fact]
    public async Task AFileThatChangesWhileItIsCopiedStays()
    {
        await using var s = await StartAsync(otherVolume: true);
        var item = await s.StatAsync("/In/a.pdf");
        s.Files.BeforeDelete = path =>
        {
            s.Files.BeforeDelete = null;
            File.WriteAllText(path, "Edited by the user");
        };

        Assert.Equal(ErrorCode.Changed, Code(await s.C.DeleteAsync(s.F.ShareId, item, DeleteReason.Document)));

        Assert.Equal("Edited by the user", File.ReadAllText(s.F.Native("/In/a.pdf")));
        Assert.Empty(Files(s.Trash));
    }

    [Fact]
    public async Task ACopyStaysIfTheOldFileIsGone()
    {
        // E.g. the connection to a network drive was lost right after it was deleted there.
        await using var s = await StartAsync(otherVolume: true);
        var item = await s.StatAsync("/In/a.pdf");
        s.Files.BeforeDelete = File.Delete;

        Assert.Equal(ErrorCode.NotFound, Code(await s.C.DeleteAsync(s.F.ShareId, item, DeleteReason.Document)));

        Assert.Equal("Invoice", File.ReadAllText(s.InTrash(TrashPath)));
        Assert.Equal(TrashPath, Result(await s.C.FindDeletedAsync(s.F.ShareId, item)).TrashPath);
    }

    [Fact]
    public async Task TheFormerTrashFolderStillWorks()
    {
        await using var s = await StartAsync();
        var trashed = Result(await s.C.DeleteAsync(s.F.ShareId, await s.StatAsync("/In/a.pdf"), DeleteReason.Document));
        var other = Path.Combine(s.F.DataDirectory, "Other trash");

        await s.F.Engine.SetTrashFolderAsync(other);
        await s.F.Engine.SetTrashFolderAsync(null);
        await s.F.Engine.SetSharesAsync(s.F.Engine.Settings.Shares.Select(x => x with { Name = "Renamed: *" }).ToList());

        Assert.Equal([s.Trash, other], new SettingsStore(s.F.Paths).Load().Settings.FormerTrashFolders);
        Assert.Null(Code(await s.RestoreAsync(trashed)));
        Assert.Equal("Invoice", File.ReadAllText(s.F.Native("/In/a.pdf")));
        Assert.Equal(DeleteResultBody.Deleted, Result(await s.C.DeleteAsync(s.F.ShareId, await s.StatAsync("/In/a.pdf"), DeleteReason.Document)).Location);
    }

    [Fact]
    public async Task ATrashFolderInAShareIsNeverIndexedServedOrATarget()
    {
        await using var s = await StartAsync();
        await s.F.Engine.SetTrashFolderAsync(s.F.Native("/paperless-trash"));
        await EngineFixture.WaitUntilAsync(() => s.F.Engine.Index.Database.CountFiles(s.F.ShareId) == 2);
        var trashed = Result(await s.C.DeleteAsync(s.F.ShareId, await s.StatAsync("/In/a.pdf"), DeleteReason.Document));
        var path = "/paperless-trash" + trashed.TrashPath;
        Assert.True(File.Exists(s.F.Native(path)));

        await s.F.Engine.Index.RescanAllAsync();
        await EngineFixture.WaitUntilAsync(() => s.F.Engine.Index.Database.CountFiles(s.F.ShareId) == 1);
        Assert.Equal(ErrorCode.OutsideShare, Code(await s.C.StatAsync(s.F.ShareId, path)));
        var folder = path[..path.LastIndexOf('/')];
        Assert.Equal(ErrorCode.OutsideShare, Code(await s.C.ListFolderAsync(s.F.ShareId, folder)));
        Assert.Equal(ErrorCode.Refused, Code(await s.C.MoveAsync(s.F.ShareId, await s.StatAsync("/In/copy.pdf"), folder, "b.pdf")));
        Assert.Equal(ErrorCode.OutsideShare, (await s.C.UploadAsync(s.F.ShareId, folder, "b.pdf", [1])).Error!.Code);
        Assert.Equal(ErrorCode.OutsideShare, (await s.C.UploadAsync(s.F.ShareId, "/.Paperless-Trash new", "b.pdf", [1])).Error!.Code);
        await Assert.ThrowsAsync<ArgumentException>(() => s.F.Engine.SetSharesAsync([new ShareSettings { ShareId = "s-x", Name = "x", Path = s.F.Native(folder) }]));
        Assert.Null(Code(await s.RestoreAsync(trashed)));
    }

    [Fact]
    public async Task ALinkInTheTrashFolderIsNotFollowed()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // creating links needs special rights there
        }

        await using var s = await StartAsync();
        var outside = Path.Combine(s.F.DataDirectory, "outside");
        Directory.CreateDirectory(Path.Combine(outside, "In"));
        Directory.CreateSymbolicLink(Path.Combine(s.Trash, ".paperless-trash Documents (docs)"), outside);

        Assert.Equal(ErrorCode.Refused, Code(await s.C.DeleteAsync(s.F.ShareId, await s.StatAsync("/In/a.pdf"), DeleteReason.Document)));

        Assert.True(File.Exists(s.F.Native("/In/a.pdf")));
        Assert.Empty(Files(outside));
    }

    [Fact]
    public async Task TheServerLearnsAboutTheTrashFolderAndTheRecycleBin()
    {
        await using var s = await StartAsync(Drive.Bin, trash: false);
        await s.F.Engine.SetTrashFolderAsync(s.Trash);

        var body = (await s.C.WaitForAsync(MessageType.SharesChanged, m => m.Body.GetProperty("trash_folder").ValueKind == JsonValueKind.String))
            .Body.Deserialize(ProtocolJsonContext.Default.SharesChangedBody)!;

        Assert.Equal(s.Trash, body.TrashFolder);
        Assert.True(Assert.Single(body.Shares).RecycleBin);
        Assert.Equal(s.Trash, s.F.Engine.CreateHello().TrashFolder);
        Assert.Contains("delete", s.F.Engine.CreateHello().Features);
        Assert.Equal(s.Trash, s.F.Engine.GetStatus().TrashFolder);
    }

    [Fact]
    public async Task UnusableTrashFoldersAreRefused()
    {
        await using var s = await StartAsync();

        Assert.Equal(TrashFolderProblem.Invalid, await s.F.Engine.SetTrashFolderAsync("relative"));
        Assert.Equal(TrashFolderProblem.Invalid, await s.F.Engine.SetTrashFolderAsync(Path.Combine(s.Trash, ".paperless-trash x (y)", "z")));
        Assert.Equal(TrashFolderProblem.NotWritable, await s.F.Engine.SetTrashFolderAsync(s.F.Native("/In/a.pdf")));

        Assert.Equal(s.Trash, s.F.Engine.Settings.TrashFolder);
    }

    [Fact]
    public async Task APausedAgentDoesNothing()
    {
        await using var s = await StartAsync();
        var trashed = Result(await s.C.DeleteAsync(s.F.ShareId, await s.StatAsync("/In/a.pdf"), DeleteReason.Document));
        await s.F.Engine.SetPausedAsync(true);

        Assert.Equal(ErrorCode.Busy, Code(await s.RestoreAsync(trashed)));
        Assert.Equal(ErrorCode.Busy, Code(await s.PurgeAsync(trashed)));
        Assert.Equal([s.InTrash(TrashPath)], Files(s.Trash));
    }
}
