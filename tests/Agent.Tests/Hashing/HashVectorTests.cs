using System.Text;
using System.Text.Json;
using PaperlessAgent.Core.Hashing;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Hashing;

public class HashVectorTests
{
    public sealed record Vector(string Name, string Generator, string? Input, int Size, string Sha256, string QuickXorHash);

    public static TheoryData<string> VectorNames()
    {
        var data = new TheoryData<string>();
        foreach (var v in LoadVectors())
        {
            data.Add(v.Name);
        }

        return data;
    }

    internal static IReadOnlyList<Vector> LoadVectors()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "hash_vectors.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("vectors").EnumerateArray().Select(e => new Vector(
            e.GetProperty("name").GetString()!,
            e.GetProperty("generator").GetString()!,
            e.TryGetProperty("input", out var input) ? input.GetString() : null,
            e.GetProperty("size").GetInt32(),
            e.GetProperty("sha256").GetString()!,
            e.GetProperty("quick_xor_hash").GetString()!)).ToList();
    }

    internal static byte[] Materialize(Vector v) => v.Generator switch
    {
        "utf8" => Encoding.UTF8.GetBytes(v.Input!),
        "pattern" => Enumerable.Range(0, v.Size).Select(i => (byte)((i * 31) + 7)).ToArray(),
        _ => throw new InvalidOperationException(v.Generator),
    };

    [Theory]
    [MemberData(nameof(VectorNames))]
    public void BytesMatchSharedVectors(string name)
    {
        var v = LoadVectors().Single(x => x.Name == name);
        var data = Materialize(v);
        Assert.Equal(v.Size, data.Length);

        var hashes = ContentHasher.HashBytes(data);

        Assert.Equal(v.Sha256, hashes.Sha256);
        Assert.Equal(v.QuickXorHash, hashes.QuickXorHash);
        Assert.Equal(v.Size, hashes.Size);
    }

    [Theory]
    [MemberData(nameof(VectorNames))]
    public void IncrementalAppendInOddChunksMatchesVectors(string name)
    {
        var v = LoadVectors().Single(x => x.Name == name);
        var data = Materialize(v);
        var hash = new QuickXorHash();
        var offset = 0;
        var chunk = 1;
        while (offset < data.Length)
        {
            var n = Math.Min(chunk, data.Length - offset);
            hash.Append(data.AsSpan(offset, n));
            offset += n;
            chunk = (chunk * 7 % 397) + 1;
        }

        Assert.Equal(v.QuickXorHash, hash.GetHashBase64());
    }

    [Theory]
    [MemberData(nameof(VectorNames))]
    public async Task FileHashMatchesVectors(string name)
    {
        var v = LoadVectors().Single(x => x.Name == name);
        using var dir = new TempDirectory();
        var file = dir.Combine("f.bin");
        await File.WriteAllBytesAsync(file, Materialize(v));

        var hashes = await ContentHasher.HashFileAsync(file);

        Assert.Equal(v.Sha256, hashes.Sha256);
        Assert.Equal(v.QuickXorHash, hashes.QuickXorHash);
    }

    [Fact]
    public void EmptyHashIsZeroRegister() =>
        Assert.Equal(Convert.ToBase64String(new byte[20]), QuickXorHash.HashBase64([]));

    [Fact]
    public void HashingDoesNotBlockWritersOrDeleters()
    {
        using var dir = new TempDirectory();
        var file = dir.Combine("open.bin");
        File.WriteAllBytes(file, new byte[1000]);

        using (ContentHasher.OpenShared(file))
        {
            // Another program can still write to, and delete, the file while we hold it.
            using (var writer = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                writer.WriteByte(1);
            }

            File.Delete(file);
        }

        Assert.False(File.Exists(file));
    }
}
