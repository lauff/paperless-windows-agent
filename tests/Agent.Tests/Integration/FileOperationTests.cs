using System.Text.Json;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.Core.Platform;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.MockServer;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Integration;

/// <summary>#41: modes, <c>list_folder</c>, <c>move</c> and <c>delete</c> over the connection.</summary>
public sealed class FileOperationTests
{
    private const string Second = "s-second";

    private static async Task<(EngineFixture Fixture, MockAgentConnection Connection)> StartAsync(ShareMode mode, Func<AgentEngineOptions, AgentEngineOptions>? configure = null)
    {
        var f = await EngineFixture.StartAsync(
            beforeStart: fx =>
            {
                fx.Write("/In/a.pdf", "Invoice");
                fx.Write("/In/taken.pdf", "Other");
            },
            configureEngine: configure);
        await f.Engine.SetModeAsync(f.ShareId, mode);
        return (f, await f.ConnectedAsync());
    }

    private static async Task<string> AddSecondShareAsync(EngineFixture f, ShareMode mode)
    {
        var root = Path.Combine(f.DataDirectory, "Second");
        Directory.CreateDirectory(root);
        await f.Engine.SetSharesAsync([.. f.Engine.Settings.Shares, new ShareSettings { ShareId = Second, Name = "Second", Path = root, Mode = mode }]);
        await EngineFixture.WaitUntilAsync(() => f.Engine.GetServableShare(Second) is not null);
        return root;
    }

    private static async Task<Item> StatAsync(MockAgentConnection c, string share, string path) =>
        (await c.StatAsync(share, path)).Body.Deserialize(ProtocolJsonContext.Default.StatResultBody)!.Item!;

    private static string? Code(Envelope message) =>
        message.Type == MessageType.Error ? message.Body.Deserialize(ProtocolJsonContext.Default.ErrorBody)!.Code : null;

    /// <summary>Every file and folder with content and time.</summary>
    private static string[] Snapshot(string root) =>
        Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(p => File.Exists(p) ? $"{p}|{File.ReadAllText(p)}|{File.GetLastWriteTimeUtc(p):O}" : p)
            .ToArray();

    [Theory]
    [InlineData(ShareMode.ReadOnly)]
    [InlineData(ShareMode.UploadOnly)]
    public async Task LowerModesChangeNoExistingFileWhateverTheServerAsks(ShareMode mode)
    {
        var (f, c) = await StartAsync(mode);
        await using var _ = f;
        await AddSecondShareAsync(f, ShareMode.MoveRename);
        var item = await StatAsync(c, f.ShareId, "/In/a.pdf");
        var before = Snapshot(f.ShareRoot);

        Assert.Equal(ErrorCode.ModeNotAllowed, Code(await c.MoveAsync(f.ShareId, item, "/In", "b.pdf")));
        Assert.Equal(ErrorCode.ModeNotAllowed, Code(await c.MoveAsync(f.ShareId, item, "/New", "a.pdf")));
        Assert.Equal(ErrorCode.ModeNotAllowed, Code(await c.MoveAsync(f.ShareId, item, "/", "a.pdf", Second)));
        Assert.Equal(ErrorCode.ModeNotAllowed, Code(await c.DeleteAsync(f.ShareId, item, DeleteReason.Moved)));
        Assert.Equal(ErrorCode.ModeNotAllowed, Code(await c.DeleteAsync(f.ShareId, item, DeleteReason.Document)));
        Assert.Equal(ErrorCode.ModeNotAllowed, Code(await c.DeleteAsync(f.ShareId, item, DeleteReason.Identical)));
        Assert.NotNull(Code(await c.DeleteAsync(f.ShareId, item, DeleteReason.UndoUpload)));

        Assert.Equal(before, Snapshot(f.ShareRoot));
    }

    [Fact]
    public async Task MoveReportsTheFileWithItsIdAndHashes()
    {
        var (f, c) = await StartAsync(ShareMode.MoveRename);
        await using var _ = f;
        await EngineFixture.WaitUntilAsync(() => f.Engine.Index.Database.CountFilesWithoutHashes() == 0);
        var item = await StatAsync(c, f.ShareId, "/In/a.pdf");
        Assert.NotNull(item.Sha256);

        var reply = await c.MoveAsync(f.ShareId, item, "/2026/Invoices", "Invoice.pdf");

        var moved = reply.Body.Deserialize(ProtocolJsonContext.Default.MoveResultBody)!;
        Assert.Equal("/2026/Invoices/Invoice.pdf", moved.Path);
        Assert.Equivalent(item with { Path = moved.Path }, moved.Item);
        Assert.Equal("Invoice", File.ReadAllText(f.Native(moved.Path)));
        var now = await StatAsync(c, f.ShareId, moved.Path);
        Assert.Equal((item.FileId, item.Size, item.Modified, item.Created), (now.FileId, now.Size, now.Modified, now.Created));
    }

    [Fact]
    public async Task TheIndexSeesAMoveNotANewFile()
    {
        var (f, c) = await StartAsync(ShareMode.MoveRename);
        await using var _ = f;
        await EngineFixture.WaitUntilAsync(() => f.Engine.Index.Database.CountFilesWithoutHashes() == 0);
        var cursor = f.Engine.Index.Database.CurrentCursor();
        var item = await StatAsync(c, f.ShareId, "/In/a.pdf");

        Assert.Null(Code(await c.MoveAsync(f.ShareId, item, "/New", "b.pdf")));

        await EngineFixture.WaitUntilAsync(() => f.Engine.Index.Database.GetChanges(f.ShareId, cursor, 10).Changes.Count > 0);
        var change = Assert.Single(f.Engine.Index.Database.GetChanges(f.ShareId, cursor, 10).Changes);
        Assert.Equal((ChangeKind.Moved, "/In/a.pdf", "/New/b.pdf"), (change.Kind, change.OldPath, change.Item.Path));
        Assert.Equal(item.Sha256, change.Item.Sha256);
    }

    [Fact]
    public async Task AFailedMoveRemovesTheFoldersItCreated()
    {
        var (f, c) = await StartAsync(ShareMode.MoveRename);
        await using var _ = f;
        var item = await StatAsync(c, f.ShareId, "/In/a.pdf");
        var before = Snapshot(f.ShareRoot);

        Assert.Equal(ErrorCode.Changed, Code(await c.MoveAsync(f.ShareId, item with { Size = 1 }, "/New/Deeper", "a.pdf")));
        Assert.Equal(ErrorCode.NameTaken, Code(await c.MoveAsync(f.ShareId, item, "/In", "taken.pdf")));

        Assert.Equal(before, Snapshot(f.ShareRoot));
    }

    [Theory]
    [InlineData("/..", "a.pdf", ErrorCode.Refused)]
    [InlineData("/In/taken.pdf", "a.pdf", ErrorCode.Refused)]
    [InlineData("/In", "CON.pdf", ErrorCode.Refused)]
    [InlineData("/In", "a.pdf:x", ErrorCode.Refused)]
    [InlineData("/In", ".paperless-upload-1.tmp", ErrorCode.Refused)]
    [InlineData("/In", "../b.pdf", ErrorCode.InvalidRequest)]
    [InlineData("/In", "..", ErrorCode.Refused)]
    [InlineData("/In", "", ErrorCode.InvalidRequest)]
    [InlineData("In", "a.pdf", ErrorCode.InvalidRequest)]
    public async Task InvalidTargetsChangeNothing(string folder, string name, string code)
    {
        var (f, c) = await StartAsync(ShareMode.MoveRename);
        await using var _ = f;
        var item = await StatAsync(c, f.ShareId, "/In/a.pdf");
        var before = Snapshot(f.DataDirectory + "/Documents");

        Assert.Equal(code, Code(await c.MoveAsync(f.ShareId, item, folder, name)));

        Assert.Equal(before, Snapshot(f.DataDirectory + "/Documents"));
    }

    [Fact]
    public async Task ALinkOutOfTheFolderIsNoTarget()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // creating links needs special rights there
        }

        var (f, c) = await StartAsync(ShareMode.MoveRename);
        await using var _ = f;
        var outside = Path.Combine(f.DataDirectory, "outside");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(f.Native("/link"), outside);
        var item = await StatAsync(c, f.ShareId, "/In/a.pdf");

        Assert.Equal(ErrorCode.Refused, Code(await c.MoveAsync(f.ShareId, item, "/link/new", "a.pdf")));
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [Fact]
    public async Task FilesMoveBetweenTwoFoldersOfThePc()
    {
        var (f, c) = await StartAsync(ShareMode.MoveRename);
        await using var _ = f;
        var second = await AddSecondShareAsync(f, ShareMode.UploadOnly);
        var item = await StatAsync(c, f.ShareId, "/In/a.pdf");

        var moved = (await c.MoveAsync(f.ShareId, item, "/Sorted", "a.pdf", Second)).Body.Deserialize(ProtocolJsonContext.Default.MoveResultBody)!;

        Assert.Equal("/Sorted/a.pdf", moved.Path);
        Assert.Equal(item.FileId, moved.Item.FileId);
        Assert.Equal("Invoice", File.ReadAllText(Path.Combine(second, "Sorted", "a.pdf")));
        Assert.False(File.Exists(f.Native("/In/a.pdf")));
    }

    [Fact]
    public async Task NothingMovesIntoAReadOnlyFolder()
    {
        var (f, c) = await StartAsync(ShareMode.MoveRename);
        await using var _ = f;
        var second = await AddSecondShareAsync(f, ShareMode.ReadOnly);
        var item = await StatAsync(c, f.ShareId, "/In/a.pdf");

        Assert.Equal(ErrorCode.ModeNotAllowed, Code(await c.MoveAsync(f.ShareId, item, "/", "a.pdf", Second)));

        Assert.Empty(Directory.GetFileSystemEntries(second));
        Assert.True(File.Exists(f.Native("/In/a.pdf")));
    }

    [Theory]
    [InlineData(FileOperationError.OtherVolume, ErrorCode.OtherVolume)]
    [InlineData(FileOperationError.Locked, ErrorCode.Locked)]
    [InlineData(FileOperationError.AccessDenied, ErrorCode.AccessDenied)]
    [InlineData(FileOperationError.Temporary, ErrorCode.Busy)]
    public async Task ProblemsOfTheFileSystemAreReported(FileOperationError error, string code)
    {
        var (f, c) = await StartAsync(ShareMode.MoveRename, o => o with { FileOperations = new FakeOperations { Error = error } });
        await using var _ = f;
        var item = await StatAsync(c, f.ShareId, "/In/a.pdf");

        Assert.Equal(code, Code(await c.MoveAsync(f.ShareId, item, "/New", "a.pdf")));
        Assert.Equal(code, Code(await c.DeleteAsync(f.ShareId, item, DeleteReason.Moved)));

        Assert.False(Directory.Exists(f.Native("/New")));
    }

    [Theory]
    [InlineData(true, DeleteResultBody.RecycleBin)]
    [InlineData(false, DeleteResultBody.Deleted)]
    public async Task TheAnswerSaysWhereARemovedFileIs(bool recycled, string location)
    {
        var fake = new FakeOperations { Recycled = recycled };
        var (f, c) = await StartAsync(ShareMode.MoveRename, o => o with { FileOperations = fake });
        await using var _ = f;
        var item = await StatAsync(c, f.ShareId, "/In/a.pdf");

        var reply = await c.DeleteAsync(f.ShareId, item, DeleteReason.Moved);

        Assert.Equal(location, reply.Body.Deserialize(ProtocolJsonContext.Default.DeleteResultBody)!.Location);
        Assert.Equal([f.Native("/In/a.pdf")], fake.Removed);
    }

    [Fact]
    public async Task AnUploadCanBeTakenBackUntilItIsChanged()
    {
        var (f, c) = await StartAsync(ShareMode.UploadOnly);
        await using var _ = f;
        var kept = (await c.UploadAsync(f.ShareId, "/", "kept.pdf", [1, 2, 3])).Result!.Item;
        var undone = (await c.UploadAsync(f.ShareId, "/", "undone.pdf", [1, 2, 3])).Result!.Item;
        File.WriteAllText(f.Native("/kept.pdf"), "edited");

        Assert.Equal(ErrorCode.Changed, Code(await c.DeleteAsync(f.ShareId, kept, DeleteReason.UndoUpload)));
        Assert.Equal(ErrorCode.Changed, Code(await c.DeleteAsync(f.ShareId, await StatAsync(c, f.ShareId, "/kept.pdf"), DeleteReason.UndoUpload)));
        var reply = await c.DeleteAsync(f.ShareId, undone, DeleteReason.UndoUpload);

        Assert.Equal(DeleteResultBody.Deleted, reply.Body.Deserialize(ProtocolJsonContext.Default.DeleteResultBody)!.Location);
        Assert.False(File.Exists(f.Native("/undone.pdf")));
        Assert.Equal("edited", File.ReadAllText(f.Native("/kept.pdf")));
    }

    [Fact]
    public async Task UploadsReportATakenNameIfAsked()
    {
        var (f, c) = await StartAsync(ShareMode.UploadOnly);
        await using var _ = f;
        var before = Snapshot(f.ShareRoot);

        var early = await c.UploadAsync(f.ShareId, "/In", "taken.pdf", [1], new UploadBehavior { Conflict = "fail" });
        Assert.Equal(ErrorCode.NameTaken, early.Error!.Code);
        Assert.Null(early.Ready);

        // The name is taken while the data is on its way.
        var late = await c.UploadAsync(f.ShareId, "/In", "new.pdf", [1], new UploadBehavior
        {
            Conflict = "fail",
            AfterReady = () => File.WriteAllTextAsync(f.Native("/In/new.pdf"), "by hand"),
        });
        Assert.Equal(ErrorCode.NameTaken, late.Error!.Code);
        Assert.Equal("by hand", File.ReadAllText(f.Native("/In/new.pdf")));
        File.Delete(f.Native("/In/new.pdf"));
        Assert.Equal(before, Snapshot(f.ShareRoot));
    }

    [Fact]
    public async Task APausedAgentChangesNothing()
    {
        var (f, c) = await StartAsync(ShareMode.MoveRename);
        await using var _ = f;
        var item = await StatAsync(c, f.ShareId, "/In/a.pdf");
        await f.Engine.SetPausedAsync(true);

        Assert.Equal(ErrorCode.Busy, Code(await c.MoveAsync(f.ShareId, item, "/In", "b.pdf")));
        Assert.Equal(ErrorCode.Busy, Code(await c.DeleteAsync(f.ShareId, item, DeleteReason.Moved)));
        Assert.True(File.Exists(f.Native("/In/a.pdf")));
    }

    [Fact]
    public async Task AnUnavailableFolderIsNotTakenForMissingFiles()
    {
        var (f, c) = await StartAsync(ShareMode.MoveRename);
        await using var _ = f;
        var item = await StatAsync(c, f.ShareId, "/In/a.pdf");
        Directory.Move(f.ShareRoot, f.ShareRoot + "-unplugged");

        Assert.Equal(ErrorCode.Busy, Code(await c.StatAsync(f.ShareId, "/In/a.pdf")));
        Assert.Equal(ErrorCode.Busy, Code(await c.ListFolderAsync(f.ShareId, "/In")));
        Assert.Equal(ErrorCode.Busy, Code(await c.MoveAsync(f.ShareId, item, "/In", "b.pdf")));
        Assert.Equal(ErrorCode.Busy, Code(await c.DeleteAsync(f.ShareId, item, DeleteReason.Moved)));
    }

    // ---- taking over the server's mode after the update ---------------------------------

    private static void WriteOldSettings(EngineFixture f, bool uploadsAllowed) =>
        new SettingsStore(f.Paths).Save(new AgentSettings
        {
            ServerUrl = f.Server.BaseUrl,
            Shares = [new ShareSettings { ShareId = f.ShareId, Name = "Documents", Path = f.ShareRoot, UploadsAllowed = uploadsAllowed }],
        });

    [Theory]
    [InlineData(true, "upload_only", ShareMode.UploadOnly)]
    [InlineData(true, "read_only", ShareMode.ReadOnly)] // uploads were switched off on the server
    [InlineData(true, "move_rename", ShareMode.UploadOnly)] // never more than before
    [InlineData(false, "upload_only", ShareMode.ReadOnly)]
    [InlineData(false, "move_rename_delete", ShareMode.ReadOnly)]
    public async Task TheServersModeIsTakenOverOnce(bool uploadsAllowed, string server, ShareMode expected)
    {
        await using var f = await EngineFixture.StartAsync(o => o.ShareModes["s-docs"] = server, fx => WriteOldSettings(fx, uploadsAllowed));
        var c = await f.ConnectedAsync();
        var hello = Assert.Single(c.Hello!.Shares);
        Assert.Null(hello.Mode);
        Assert.Equal(uploadsAllowed, hello.UploadsAllowed);

        var message = await c.WaitForAsync(MessageType.SharesChanged);

        var share = Assert.Single(message.Body.Deserialize(ProtocolJsonContext.Default.SharesChangedBody)!.Shares);
        Assert.Equal(expected.ToProtocol(), share.Mode);
        Assert.Equal(expected != ShareMode.ReadOnly, share.UploadsAllowed);
        Assert.Equal(expected, Assert.Single(new SettingsStore(f.Paths).Load().Settings.Shares).Mode);

        // From now on the user decides.
        await f.Engine.SetModeAsync(f.ShareId, ShareMode.MoveRename);
        await c.WaitForAsync(MessageType.SharesChanged);
        await f.Engine.SetSharesAsync(f.Engine.Settings.Shares);
        await c.WaitForAsync(MessageType.SharesChanged);
        Assert.Equal(ShareMode.MoveRename, Assert.Single(f.Engine.GetStatus().Shares).Mode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("something_newer")]
    public async Task WithAnOldServerTheOldSettingApplies(string? server)
    {
        await using var f = await EngineFixture.StartAsync(
            o =>
            {
                if (server is not null)
                {
                    o.ShareModes["s-docs"] = server;
                }
            },
            fx => WriteOldSettings(fx, uploadsAllowed: true));
        var c = await f.ConnectedAsync();

        Assert.Null((await c.UploadAsync(f.ShareId, "/", "new.pdf", [1])).Error);

        Assert.Null(Assert.Single(f.Engine.Settings.Shares).Mode);
        Assert.Equal(ShareMode.UploadOnly, Assert.Single(f.Engine.GetStatus().Shares).Mode);
        Assert.Equal(ErrorCode.ModeNotAllowed, Code(await c.MoveAsync(f.ShareId, await StatAsync(c, f.ShareId, "/new.pdf"), "/", "b.pdf")));
    }

    [Fact]
    public async Task RenamingAFolderBeforeTheTakeoverDoesNotFixItsMode()
    {
        await using var f = await EngineFixture.StartAsync(beforeStart: fx => WriteOldSettings(fx, uploadsAllowed: true));
        await f.ConnectedAsync();

        await f.Engine.SetSharesAsync([new ShareSettings { ShareId = f.ShareId, Name = "Renamed", Path = f.ShareRoot }]);

        var share = Assert.Single(f.Engine.Settings.Shares);
        Assert.Null(share.Mode);
        Assert.True(share.UploadsAllowed);
    }

    [Fact]
    public async Task ANewFolderIsReadOnly()
    {
        await using var f = await EngineFixture.StartAsync(o => o.ShareModes[Second] = "move_rename");
        await f.ConnectedAsync();
        var root = Path.Combine(f.DataDirectory, "Second");
        Directory.CreateDirectory(root);

        await f.Engine.SetSharesAsync([.. f.Engine.Settings.Shares, new ShareSettings { ShareId = Second, Name = "Second", Path = root }]);

        Assert.Equal(ShareMode.ReadOnly, f.Engine.Settings.Shares[1].Mode);
    }

    private sealed class FakeOperations : IFileOperations
    {
        public FileOperationError? Error { get; init; }

        public bool Recycled { get; init; }

        public List<string> Removed { get; } = [];

        public void Move(string source, string target, ExpectedFile expected) => Fail();

        public bool HasRecycleBin(string path) => Recycled;

        public bool TryRecycle(string path, ExpectedFile expected)
        {
            Fail();
            if (Recycled)
            {
                Removed.Add(path);
            }

            return Recycled;
        }

        public void Delete(string path, ExpectedFile expected)
        {
            Fail();
            Removed.Add(path);
        }

        public RecycledFile? FindRecycled(string folder, ExpectedFile expected) => null;

        public void Restore(RecycledFile recycled, string target, ExpectedFile expected) => Fail();

        private void Fail()
        {
            if (Error is { } error)
            {
                throw new FileOperationException(error, "test");
            }
        }
    }
}
