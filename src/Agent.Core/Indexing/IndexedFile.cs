using PaperlessAgent.Core.Protocol;

namespace PaperlessAgent.Core.Indexing;

/// <summary>A file as recorded in the local index.</summary>
public sealed record IndexedFile
{
    public required string ShareId { get; init; }

    /// <summary>Comparison key of <see cref="Path"/> (upper-cased on case-insensitive file systems).</summary>
    public required string Key { get; init; }

    /// <summary>Protocol path (<c>/a/b.pdf</c>).</summary>
    public required string Path { get; init; }

    public string? FileId { get; init; }

    public long Size { get; init; }

    /// <summary>Last write time, UTC ticks.</summary>
    public long ModifiedTicks { get; init; }

    /// <summary>Creation time, UTC ticks.</summary>
    public long CreatedTicks { get; init; }

    public bool ReadOnly { get; init; }

    public string? Sha256 { get; init; }

    public string? QuickXorHash { get; init; }

    public bool HasHashes => Sha256 is not null && QuickXorHash is not null;

    public DateTimeOffset Modified => new(ModifiedTicks, TimeSpan.Zero);

    /// <summary>True if size or modification time differ (content may have changed).</summary>
    public bool ContentMayDiffer(IndexedFile other) => Size != other.Size || ModifiedTicks != other.ModifiedTicks;

    public Item ToItem() => new()
    {
        FileId = FileId,
        Path = Path,
        Size = Size,
        Modified = Modified,
        Created = CreatedTicks == 0 ? null : new DateTimeOffset(CreatedTicks, TimeSpan.Zero),
        Sha256 = Sha256,
        QuickXorHash = QuickXorHash,
        Attributes = ReadOnly ? ["readonly"] : [],
    };
}

/// <summary>A change to apply to the index; each one also appends a journal entry.</summary>
public abstract record IndexMutation
{
    private IndexMutation()
    {
    }

    public sealed record Created(IndexedFile File) : IndexMutation;

    public sealed record Modified(IndexedFile File) : IndexMutation;

    public sealed record Moved(IndexedFile Old, IndexedFile File) : IndexMutation;

    public sealed record Deleted(IndexedFile Old) : IndexMutation;
}

/// <summary>Result page of <see cref="IndexDatabase.GetChanges"/>.</summary>
public sealed record ChangesPage(IReadOnlyList<Change> Changes, string? Cursor, bool HasMore, bool Reset);

/// <summary>Result page of <see cref="IndexDatabase.List"/>.</summary>
public sealed record ListPage(IReadOnlyList<Item> Items, string? PageToken, string? Cursor);
