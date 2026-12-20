using PaperlessAgent.Core.Indexing;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Indexing;

public sealed class IndexDatabaseTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly IndexDatabase _db;

    public IndexDatabaseTests()
    {
        _db = new IndexDatabase(_dir.Combine("index.db"));
        _db.EnsureShare("s-1");
    }

    public void Dispose()
    {
        _db.Dispose();
        _dir.Dispose();
    }

    private static IndexedFile File(string path, string share = "s-1", long size = 1, string? id = null) => new()
    {
        ShareId = share,
        Key = path,
        Path = path,
        FileId = id ?? "v:" + path,
        Size = size,
        ModifiedTicks = 638_000_000_000_000_000,
        CreatedTicks = 638_000_000_000_000_000,
    };

    private void Create(params string[] paths) =>
        _db.Apply("s-1", paths.Select(p => (IndexMutation)new IndexMutation.Created(File(p))).ToList());

    [Fact]
    public void CursorFormatContainsEpoch()
    {
        Assert.Matches(@"^j:[0-9a-f]{12}\.\d+$", _db.CurrentCursor());
        Assert.True(JournalCursor.TryParse(_db.CurrentCursor(), out var c));
        Assert.Equal(_db.Epoch, c.Epoch);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("48211")]
    [InlineData("j:")]
    [InlineData("j:abc")]
    [InlineData("j:abc.")]
    [InlineData("j:abc.-1")]
    [InlineData("j:otherepoch.0")]
    public void InvalidOrForeignCursorsAnswerReset(string? cursor)
    {
        var page = _db.GetChanges("s-1", cursor, 100);
        Assert.True(page.Reset);
        Assert.Empty(page.Changes);
        Assert.Null(page.Cursor);
    }

    [Fact]
    public void CursorFromTheFutureAnswersReset()
    {
        var page = _db.GetChanges("s-1", new JournalCursor(_db.Epoch, 999).ToString(), 100);
        Assert.True(page.Reset);
    }

    [Fact]
    public void UnknownShareAnswersReset() => Assert.True(_db.GetChanges("s-unknown", _db.CurrentCursor(), 10).Reset);

    [Fact]
    public void ChangesArePagedInOrder()
    {
        var start = _db.CurrentCursor();
        Create("/1", "/2", "/3", "/4", "/5");

        var page1 = _db.GetChanges("s-1", start, 2);
        var page2 = _db.GetChanges("s-1", page1.Cursor, 2);
        var page3 = _db.GetChanges("s-1", page2.Cursor, 2);
        var page4 = _db.GetChanges("s-1", page3.Cursor, 2);

        Assert.Equal(["/1", "/2"], page1.Changes.Select(c => c.Item.Path));
        Assert.True(page1.HasMore);
        Assert.Equal(["/3", "/4"], page2.Changes.Select(c => c.Item.Path));
        Assert.True(page2.HasMore);
        Assert.Equal(["/5"], page3.Changes.Select(c => c.Item.Path));
        Assert.False(page3.HasMore);
        Assert.Empty(page4.Changes);
        Assert.Equal(page3.Cursor, page4.Cursor);
    }

    [Fact]
    public void ChangesAreIsolatedPerShare()
    {
        _db.EnsureShare("s-2");
        var start = _db.CurrentCursor();
        Create("/a");
        _db.Apply("s-2", [new IndexMutation.Created(File("/b", "s-2"))]);

        Assert.Equal(["/a"], _db.GetChanges("s-1", start, 10).Changes.Select(c => c.Item.Path));
        Assert.Equal(["/b"], _db.GetChanges("s-2", start, 10).Changes.Select(c => c.Item.Path));
    }

    [Fact]
    public void CursorBeforeShareRegistrationAnswersReset()
    {
        var early = _db.CurrentCursor();
        Create("/a");
        _db.EnsureShare("s-late");

        Assert.True(_db.GetChanges("s-late", early, 10).Reset);
        Assert.False(_db.GetChanges("s-late", _db.CurrentCursor(), 10).Reset);
    }

    [Fact]
    public void JournalRecordsAllKindsWithSnapshots()
    {
        var start = _db.CurrentCursor();
        var a = File("/a", size: 1);
        _db.Apply("s-1", [new IndexMutation.Created(a)]);
        var a2 = a with { Size = 2 };
        _db.Apply("s-1", [new IndexMutation.Modified(a2)]);
        var b = a2 with { Key = "/b", Path = "/b" };
        _db.Apply("s-1", [new IndexMutation.Moved(a2, b)]);
        _db.Apply("s-1", [new IndexMutation.Deleted(b)]);

        var changes = _db.GetChanges("s-1", start, 10).Changes;

        Assert.Equal([ChangeKind.Created, ChangeKind.Modified, ChangeKind.Moved, ChangeKind.Deleted], changes.Select(c => c.Kind));
        Assert.Equal(1, changes[0].Item.Size);
        Assert.Equal(2, changes[1].Item.Size);
        Assert.Equal("/a", changes[2].OldPath);
        Assert.Equal("/b", changes[3].Item.Path);
        Assert.Equal("v:/a", changes[3].Item.FileId);
        Assert.Equal(0, _db.CountFiles("s-1"));
    }

    [Fact]
    public void TruncatedJournalAnswersResetForOldCursors()
    {
        var old = _db.CurrentCursor();
        Create("/1", "/2", "/3");
        var mid = _db.GetChanges("s-1", old, 2).Cursor;
        Create("/4");

        var removed = _db.TruncateJournal("s-1", keep: 1);

        Assert.Equal(3, removed);
        Assert.True(_db.GetChanges("s-1", old, 10).Reset);
        Assert.True(_db.GetChanges("s-1", mid, 10).Reset);
        var latest = _db.CurrentCursor();
        Assert.False(_db.GetChanges("s-1", latest, 10).Reset);
        Assert.Equal(0, _db.TruncateJournal("s-1", keep: 10));
    }

    [Fact]
    public void ListIsPagedAndEndsWithCursorFromListingStart()
    {
        Create("/c", "/a", "/b");
        var page1 = _db.List("s-1", null, 2);
        Create("/during");
        var page2 = _db.List("s-1", page1.PageToken, 2);

        Assert.Equal(["/a", "/b"], page1.Items.Select(i => i.Path));
        Assert.NotNull(page1.PageToken);
        Assert.Null(page1.Cursor);
        Assert.Null(page2.PageToken);
        Assert.NotNull(page2.Cursor);

        // The change made during listing is delivered by changes() from the returned cursor.
        var after = _db.GetChanges("s-1", page2.Cursor, 10);
        Assert.Contains(after.Changes, c => c.Item.Path == "/during");
    }

    [Fact]
    public void ListOfEmptyShareReturnsCursor()
    {
        var page = _db.List("s-1", null, 10);
        Assert.Empty(page.Items);
        Assert.Null(page.PageToken);
        Assert.Equal(_db.CurrentCursor(), page.Cursor);
    }

    [Theory]
    [InlineData("not base64!")]
    [InlineData("MTIz")]
    [InlineData("fDEyMw==")]
    public void InvalidPageTokenThrowsFormatException(string token) =>
        Assert.Throws<FormatException>(() => _db.List("s-1", token, 10));

    [Fact]
    public void ListOfUnknownShareThrows() =>
        Assert.Throws<KeyNotFoundException>(() => _db.List("s-x", null, 10));

    [Fact]
    public void RemoveShareDropsFilesAndJournal()
    {
        Create("/a");
        _db.RemoveShare("s-1");

        Assert.Equal(0, _db.CountFiles("s-1"));
        Assert.DoesNotContain("s-1", _db.GetShareIds());
        Assert.True(_db.GetChanges("s-1", "j:" + _db.Epoch + ".0", 10).Reset);
    }

    [Fact]
    public void SetHashesOnlyForTheSameVersionAndJournalsModified()
    {
        Create("/a");
        var file = _db.GetFile("s-1", "/a")!;
        var start = _db.CurrentCursor();

        Assert.False(_db.SetHashes(file with { Size = 99 }, "sha", "qxh"));
        Assert.True(_db.SetHashes(file, "sha", "qxh"));
        Assert.True(_db.SetHashes(file, "sha", "qxh"));

        var change = Assert.Single(_db.GetChanges("s-1", start, 10).Changes);
        Assert.Equal(ChangeKind.Modified, change.Kind);
        Assert.Equal("sha", change.Item.Sha256);
        Assert.Equal("qxh", change.Item.QuickXorHash);
        Assert.Equal(0, _db.CountFilesWithoutHashes());
    }

    [Fact]
    public void SetHashesForDeletedFileIsIgnored()
    {
        Create("/a");
        var file = _db.GetFile("s-1", "/a")!;
        _db.Apply("s-1", [new IndexMutation.Deleted(file)]);

        Assert.False(_db.SetHashes(file, "sha", "qxh"));
    }

    [Fact]
    public void GetFilesUnderUsesFolderBoundaries()
    {
        Create("/Docs/a", "/Docs/sub/b", "/Docs2/c", "/Docsx", "/Docs");

        var under = _db.GetFilesUnder("s-1", "/Docs");

        Assert.Equal(["/Docs", "/Docs/a", "/Docs/sub/b"], under.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void NewDatabaseHasNewEpochSoOldCursorsReset()
    {
        Create("/a");
        var cursor = _db.CurrentCursor();
        using var dir = new TempDirectory();
        using var other = new IndexDatabase(dir.Combine("rebuilt.db"));
        other.EnsureShare("s-1");

        Assert.NotEqual(_db.Epoch, other.Epoch);
        Assert.True(other.GetChanges("s-1", cursor, 10).Reset);
    }

    [Fact]
    public void EpochSurvivesReopen()
    {
        var path = _dir.Combine("reopen.db");
        string epoch;
        using (var a = new IndexDatabase(path))
        {
            epoch = a.Epoch;
        }

        using var b = new IndexDatabase(path);
        Assert.Equal(epoch, b.Epoch);
    }
}
