using PaperlessAgent.Core.Indexing;
using PaperlessAgent.Core.Platform;

namespace PaperlessAgent.Tests.Support;

/// <summary>A temp share root, an index database and a scanner.</summary>
public sealed class ShareFixture : IDisposable
{
    private readonly TempDirectory _dir = new();

    public ShareFixture(string shareId = "s-test", ScanOptions? options = null, IFileIdentityProvider? identity = null)
    {
        Root = _dir.Combine("share");
        Directory.CreateDirectory(Root);
        Database = new IndexDatabase(_dir.Combine("index.db"));
        Share = new IndexedShare(shareId, Root);
        Identity = identity ?? FileIdentityProviders.ForCurrentOs();
        Scanner = new ShareScanner(Database, Identity, options);
    }

    public string Root { get; }

    public string DataDirectory => _dir.Path;

    public IndexDatabase Database { get; }

    public IndexedShare Share { get; }

    public IFileIdentityProvider Identity { get; }

    public ShareScanner Scanner { get; }

    public string Native(string relative) =>
        Path.Combine([Root, .. relative.TrimStart('/').Split('/')]);

    public string Write(string relative, string content = "x", DateTime? modifiedUtc = null)
    {
        var path = Native(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        if (modifiedUtc is not null)
        {
            File.SetLastWriteTimeUtc(path, modifiedUtc.Value);
        }

        return path;
    }

    public ScanResult Scan() => Scanner.ScanShare(Share);

    public ScanResult ScanPaths(params string[] relative) => Scanner.ScanPaths(Share, relative.Select(Native));

    public IReadOnlyList<Core.Protocol.Change> ChangesSince(string cursor) =>
        Database.GetChanges(Share.ShareId, cursor, 10_000).Changes;

    public void Dispose()
    {
        Database.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _dir.Dispose();
    }
}
