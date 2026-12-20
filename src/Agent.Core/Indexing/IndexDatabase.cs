using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaperlessAgent.Core.Protocol;

namespace PaperlessAgent.Core.Indexing;

/// <summary>
/// SQLite index of all files in all shares plus the change journal (<c>index.db</c>).
/// One connection, serialized by a lock; every mutation batch is one transaction.
/// </summary>
public sealed class IndexDatabase : IDisposable
{
    private const int SchemaVersion = 1;
    private readonly SqliteConnection _connection;
    private readonly Lock _gate = new();

    public IndexDatabase(string databasePath)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = databasePath == ":memory:" ? SqliteOpenMode.Memory : SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };
        _connection = new SqliteConnection(builder.ToString());
        _connection.Open();
        Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON;");
        Epoch = InitializeSchema();
    }

    /// <summary>Random id of this database instance; part of every cursor.</summary>
    public string Epoch { get; }

    public void Dispose() => _connection.Dispose();

    private string InitializeSchema()
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS shares (
                share_id TEXT PRIMARY KEY,
                floor INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS files (
                share_id TEXT NOT NULL,
                key TEXT NOT NULL,
                path TEXT NOT NULL,
                file_id TEXT,
                size INTEGER NOT NULL,
                modified INTEGER NOT NULL,
                created INTEGER NOT NULL,
                readonly INTEGER NOT NULL,
                sha256 TEXT,
                qxh TEXT,
                PRIMARY KEY (share_id, key)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS files_file_id ON files (share_id, file_id);
            CREATE TABLE IF NOT EXISTS journal (
                seq INTEGER PRIMARY KEY AUTOINCREMENT,
                share_id TEXT NOT NULL,
                change TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS journal_share ON journal (share_id, seq);
            """);

        var version = ScalarString("SELECT value FROM meta WHERE key = 'schema_version'");
        if (version is null)
        {
            Execute("INSERT INTO meta (key, value) VALUES ('schema_version', $v)", ("$v", SchemaVersion.ToString(CultureInfo.InvariantCulture)));
        }
        else if (version != SchemaVersion.ToString(CultureInfo.InvariantCulture))
        {
            throw new InvalidOperationException($"Unsupported index schema version {version}.");
        }

        var epoch = ScalarString("SELECT value FROM meta WHERE key = 'epoch'");
        if (epoch is null)
        {
            epoch = Guid.NewGuid().ToString("N")[..12];
            Execute("INSERT INTO meta (key, value) VALUES ('epoch', $v)", ("$v", epoch));
        }

        return epoch;
    }

    /// <summary>Highest journal sequence number so far (0 if empty).</summary>
    public long CurrentSequence()
    {
        lock (_gate)
        {
            return CurrentSequenceCore();
        }
    }

    /// <summary>Cursor that points at "now" for a share.</summary>
    public string CurrentCursor() => new JournalCursor(Epoch, CurrentSequence()).ToString();

    public IReadOnlyList<string> GetShareIds()
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT share_id FROM shares ORDER BY share_id");
            using var reader = cmd.ExecuteReader();
            var list = new List<string>();
            while (reader.Read())
            {
                list.Add(reader.GetString(0));
            }

            return list;
        }
    }

    /// <summary>Registers a share. Cursors older than its registration are answered with reset.</summary>
    public bool EnsureShare(string shareId)
    {
        lock (_gate)
        {
            if (ShareFloor(shareId) is not null)
            {
                return false;
            }

            // Advance the sequence so that every cursor handed out before (also for an earlier
            // share with the same id) is older than the floor and answered with reset.
            using var tx = _connection.BeginTransaction();
            using var bump = Command("INSERT INTO journal (share_id, change) VALUES ('', '{}'); DELETE FROM journal WHERE share_id = '';");
            bump.Transaction = tx;
            bump.ExecuteNonQuery();
            using var cmd = Command(
                "INSERT INTO shares (share_id, floor) VALUES ($s, $f)", ("$s", shareId), ("$f", CurrentSequenceCore()));
            cmd.Transaction = tx;
            cmd.ExecuteNonQuery();
            tx.Commit();
            return true;
        }
    }

    /// <summary>Removes a share with all its files and journal entries (nothing on disk changes).</summary>
    public void RemoveShare(string shareId)
    {
        lock (_gate)
        {
            using var tx = _connection.BeginTransaction();
            foreach (var sql in new[]
                     {
                         "DELETE FROM files WHERE share_id = $s",
                         "DELETE FROM journal WHERE share_id = $s",
                         "DELETE FROM shares WHERE share_id = $s",
                     })
            {
                using var cmd = Command(sql, ("$s", shareId));
                cmd.Transaction = tx;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    /// <summary>All files of a share at or below a folder key (<c>/</c> = whole share), by key.</summary>
    public Dictionary<string, IndexedFile> GetFilesUnder(string shareId, string folderKey = "/")
    {
        lock (_gate)
        {
            SqliteCommand cmd;
            if (folderKey == "/")
            {
                cmd = Command(SelectFiles + " WHERE share_id = $s", ("$s", shareId));
            }
            else
            {
                cmd = Command(
                    SelectFiles + " WHERE share_id = $s AND (key = $k OR (key >= $lo AND key < $hi))",
                    ("$s", shareId), ("$k", folderKey), ("$lo", folderKey + "/"), ("$hi", folderKey + "0"));
            }

            using (cmd)
            {
                using var reader = cmd.ExecuteReader();
                var result = new Dictionary<string, IndexedFile>(StringComparer.Ordinal);
                while (reader.Read())
                {
                    var file = ReadFile(reader);
                    result[file.Key] = file;
                }

                return result;
            }
        }
    }

    public IndexedFile? GetFile(string shareId, string key)
    {
        lock (_gate)
        {
            using var cmd = Command(SelectFiles + " WHERE share_id = $s AND key = $k", ("$s", shareId), ("$k", key));
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadFile(reader) : null;
        }
    }

    public int CountFiles(string shareId)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT COUNT(*) FROM files WHERE share_id = $s", ("$s", shareId));
            return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Applies mutations and appends one journal entry each, atomically.</summary>
    public void Apply(string shareId, IReadOnlyCollection<IndexMutation> mutations)
    {
        if (mutations.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            using var tx = _connection.BeginTransaction();
            using var upsert = Command("""
                INSERT INTO files (share_id, key, path, file_id, size, modified, created, readonly, sha256, qxh)
                VALUES ($s, $k, $p, $id, $size, $m, $c, $ro, $sha, $qxh)
                ON CONFLICT (share_id, key) DO UPDATE SET
                    path = excluded.path, file_id = excluded.file_id, size = excluded.size,
                    modified = excluded.modified, created = excluded.created, readonly = excluded.readonly,
                    sha256 = excluded.sha256, qxh = excluded.qxh
                """);
            upsert.Transaction = tx;
            using var delete = Command("DELETE FROM files WHERE share_id = $s AND key = $k");
            delete.Transaction = tx;
            using var journal = Command("INSERT INTO journal (share_id, change) VALUES ($s, $c)");
            journal.Transaction = tx;

            foreach (var mutation in mutations)
            {
                Change change;
                switch (mutation)
                {
                    case IndexMutation.Created created:
                        Upsert(upsert, created.File);
                        change = new Change { Kind = ChangeKind.Created, Item = created.File.ToItem() };
                        break;
                    case IndexMutation.Modified modified:
                        Upsert(upsert, modified.File);
                        change = new Change { Kind = ChangeKind.Modified, Item = modified.File.ToItem() };
                        break;
                    case IndexMutation.Moved moved:
                        if (moved.Old.Key != moved.File.Key)
                        {
                            Delete(delete, moved.Old);
                        }

                        Upsert(upsert, moved.File);
                        change = new Change { Kind = ChangeKind.Moved, Item = moved.File.ToItem(), OldPath = moved.Old.Path };
                        break;
                    case IndexMutation.Deleted deleted:
                        Delete(delete, deleted.Old);
                        change = new Change { Kind = ChangeKind.Deleted, Item = deleted.Old.ToItem() };
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(mutations));
                }

                journal.Parameters.Clear();
                journal.Parameters.AddWithValue("$s", shareId);
                journal.Parameters.AddWithValue("$c", JsonSerializer.Serialize(change, ProtocolJsonContext.Default.Change));
                journal.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    /// <summary>
    /// Journal entries of a share after <paramref name="cursor"/>. Answers <c>reset</c> when the
    /// cursor is unknown, from another index epoch, older than the retained journal or the share.
    /// </summary>
    public ChangesPage GetChanges(string shareId, string? cursor, int limit)
    {
        limit = Math.Clamp(limit, 1, 10_000);
        lock (_gate)
        {
            var floor = ShareFloor(shareId);
            var current = CurrentSequenceCore();
            if (floor is null
                || !JournalCursor.TryParse(cursor, out var parsed)
                || parsed.Epoch != Epoch
                || parsed.Sequence < floor
                || parsed.Sequence > current)
            {
                return new ChangesPage([], null, HasMore: false, Reset: true);
            }

            using var cmd = Command(
                "SELECT seq, change FROM journal WHERE share_id = $s AND seq > $after ORDER BY seq LIMIT $n",
                ("$s", shareId), ("$after", parsed.Sequence), ("$n", limit + 1));
            using var reader = cmd.ExecuteReader();
            var changes = new List<Change>();
            var last = parsed.Sequence;
            var hasMore = false;
            while (reader.Read())
            {
                if (changes.Count == limit)
                {
                    hasMore = true;
                    break;
                }

                last = reader.GetInt64(0);
                changes.Add(JsonSerializer.Deserialize(reader.GetString(1), ProtocolJsonContext.Default.Change)!);
            }

            // Nothing more for this share: the cursor may jump to "now".
            var next = hasMore ? last : current;
            return new ChangesPage(changes, new JournalCursor(Epoch, next).ToString(), hasMore, Reset: false);
        }
    }

    /// <summary>
    /// Paged full listing ordered by key. The cursor on the last page is the journal position at
    /// the start of the listing, so changes made while listing are delivered by <c>changes</c>.
    /// </summary>
    public ListPage List(string shareId, string? pageToken, int pageSize)
    {
        pageSize = Math.Clamp(pageSize, 1, 10_000);
        lock (_gate)
        {
            if (ShareFloor(shareId) is null)
            {
                throw new KeyNotFoundException(shareId);
            }

            long start;
            string? afterKey;
            if (pageToken is null)
            {
                start = CurrentSequenceCore();
                afterKey = null;
            }
            else if (!TryDecodePageToken(pageToken, out start, out afterKey))
            {
                throw new FormatException("Invalid page token.");
            }

            using var cmd = afterKey is null
                ? Command(SelectFiles + " WHERE share_id = $s ORDER BY key LIMIT $n", ("$s", shareId), ("$n", pageSize + 1))
                : Command(
                    SelectFiles + " WHERE share_id = $s AND key > $k ORDER BY key LIMIT $n",
                    ("$s", shareId), ("$k", afterKey), ("$n", pageSize + 1));
            using var reader = cmd.ExecuteReader();
            var items = new List<Item>();
            string? lastKey = null;
            var more = false;
            while (reader.Read())
            {
                if (items.Count == pageSize)
                {
                    more = true;
                    break;
                }

                var file = ReadFile(reader);
                lastKey = file.Key;
                items.Add(file.ToItem());
            }

            return more
                ? new ListPage(items, EncodePageToken(start, lastKey!), null)
                : new ListPage(items, null, new JournalCursor(Epoch, start).ToString());
        }
    }

    /// <summary>Files whose hashes are missing, oldest first.</summary>
    public IReadOnlyList<IndexedFile> GetFilesWithoutHashes(int limit)
    {
        lock (_gate)
        {
            using var cmd = Command(
                SelectFiles + " WHERE sha256 IS NULL OR qxh IS NULL ORDER BY modified LIMIT $n", ("$n", limit));
            using var reader = cmd.ExecuteReader();
            var list = new List<IndexedFile>();
            while (reader.Read())
            {
                list.Add(ReadFile(reader));
            }

            return list;
        }
    }

    public int CountFilesWithoutHashes()
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT COUNT(*) FROM files WHERE sha256 IS NULL OR qxh IS NULL");
            return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Stores hashes if the file is still the same version (path, size, mtime) and journals a
    /// <c>modified</c> change. Returns false if the file changed meanwhile.
    /// </summary>
    public bool SetHashes(IndexedFile hashedVersion, string sha256, string quickXorHash)
    {
        lock (_gate)
        {
            using var tx = _connection.BeginTransaction();
            using var select = Command(
                SelectFiles + " WHERE share_id = $s AND key = $k", ("$s", hashedVersion.ShareId), ("$k", hashedVersion.Key));
            select.Transaction = tx;
            IndexedFile? current;
            using (var reader = select.ExecuteReader())
            {
                current = reader.Read() ? ReadFile(reader) : null;
            }

            if (current is null || current.ContentMayDiffer(hashedVersion) || current.Path != hashedVersion.Path)
            {
                return false;
            }

            if (current.Sha256 == sha256 && current.QuickXorHash == quickXorHash)
            {
                return true;
            }

            var updated = current with { Sha256 = sha256, QuickXorHash = quickXorHash };
            using var upsert = Command("UPDATE files SET sha256 = $sha, qxh = $qxh WHERE share_id = $s AND key = $k",
                ("$sha", sha256), ("$qxh", quickXorHash), ("$s", current.ShareId), ("$k", current.Key));
            upsert.Transaction = tx;
            upsert.ExecuteNonQuery();
            using var journal = Command("INSERT INTO journal (share_id, change) VALUES ($s, $c)",
                ("$s", current.ShareId),
                ("$c", JsonSerializer.Serialize(
                    new Change { Kind = ChangeKind.Modified, Item = updated.ToItem() }, ProtocolJsonContext.Default.Change)));
            journal.Transaction = tx;
            journal.ExecuteNonQuery();
            tx.Commit();
            return true;
        }
    }

    /// <summary>
    /// Keeps the newest <paramref name="keep"/> journal entries per share; older cursors then
    /// get <c>reset</c>. Returns the number of removed entries.
    /// </summary>
    public int TruncateJournal(string shareId, int keep)
    {
        lock (_gate)
        {
            using var tx = _connection.BeginTransaction();
            using var boundary = Command(
                "SELECT seq FROM journal WHERE share_id = $s ORDER BY seq DESC LIMIT 1 OFFSET $keep",
                ("$s", shareId), ("$keep", keep));
            boundary.Transaction = tx;
            var cut = boundary.ExecuteScalar();
            if (cut is null)
            {
                return 0;
            }

            var seq = Convert.ToInt64(cut, CultureInfo.InvariantCulture);
            using var delete = Command("DELETE FROM journal WHERE share_id = $s AND seq <= $seq", ("$s", shareId), ("$seq", seq));
            delete.Transaction = tx;
            var removed = delete.ExecuteNonQuery();
            using var floor = Command("UPDATE shares SET floor = MAX(floor, $seq) WHERE share_id = $s", ("$s", shareId), ("$seq", seq));
            floor.Transaction = tx;
            floor.ExecuteNonQuery();
            tx.Commit();
            return removed;
        }
    }

    private const string SelectFiles =
        "SELECT share_id, key, path, file_id, size, modified, created, readonly, sha256, qxh FROM files";

    private static IndexedFile ReadFile(SqliteDataReader r) => new()
    {
        ShareId = r.GetString(0),
        Key = r.GetString(1),
        Path = r.GetString(2),
        FileId = r.IsDBNull(3) ? null : r.GetString(3),
        Size = r.GetInt64(4),
        ModifiedTicks = r.GetInt64(5),
        CreatedTicks = r.GetInt64(6),
        ReadOnly = r.GetInt64(7) != 0,
        Sha256 = r.IsDBNull(8) ? null : r.GetString(8),
        QuickXorHash = r.IsDBNull(9) ? null : r.GetString(9),
    };

    private static void Upsert(SqliteCommand cmd, IndexedFile f)
    {
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$s", f.ShareId);
        cmd.Parameters.AddWithValue("$k", f.Key);
        cmd.Parameters.AddWithValue("$p", f.Path);
        cmd.Parameters.AddWithValue("$id", (object?)f.FileId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$size", f.Size);
        cmd.Parameters.AddWithValue("$m", f.ModifiedTicks);
        cmd.Parameters.AddWithValue("$c", f.CreatedTicks);
        cmd.Parameters.AddWithValue("$ro", f.ReadOnly ? 1 : 0);
        cmd.Parameters.AddWithValue("$sha", (object?)f.Sha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$qxh", (object?)f.QuickXorHash ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static void Delete(SqliteCommand cmd, IndexedFile f)
    {
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$s", f.ShareId);
        cmd.Parameters.AddWithValue("$k", f.Key);
        cmd.ExecuteNonQuery();
    }

    private long? ShareFloor(string shareId)
    {
        using var cmd = Command("SELECT floor FROM shares WHERE share_id = $s", ("$s", shareId));
        var value = cmd.ExecuteScalar();
        return value is null ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private long CurrentSequenceCore()
    {
        // AUTOINCREMENT keeps the counter in sqlite_sequence, so it never goes back after truncation.
        using var cmd = Command("SELECT seq FROM sqlite_sequence WHERE name = 'journal'");
        var value = cmd.ExecuteScalar();
        return value is null ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static string EncodePageToken(long start, string lastKey) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{start}|{lastKey}")));

    private static bool TryDecodePageToken(string token, out long start, out string? lastKey)
    {
        start = 0;
        lastKey = null;
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(token));
            var bar = text.IndexOf('|', StringComparison.Ordinal);
            if (bar <= 0 || !long.TryParse(text.AsSpan(0, bar), NumberStyles.None, CultureInfo.InvariantCulture, out start))
            {
                return false;
            }

            lastKey = text[(bar + 1)..];
            return lastKey.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private string? ScalarString(string sql)
    {
        using var cmd = Command(sql);
        return cmd.ExecuteScalar() as string;
    }

    private void Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = Command(sql, parameters);
        cmd.ExecuteNonQuery();
    }

    private SqliteCommand Command(string sql, params (string Name, object Value)[] parameters)
    {
        var cmd = _connection.CreateCommand();
#pragma warning disable CA2100 // SQL text is constant; values are always parameters.
        cmd.CommandText = sql;
#pragma warning restore CA2100
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return cmd;
    }
}
