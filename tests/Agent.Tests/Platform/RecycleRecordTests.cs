using System.Text;
using PaperlessAgent.Core.Platform;

namespace PaperlessAgent.Tests.Platform;

/// <summary>#44: the notes in the Windows Recycle Bin.</summary>
public sealed class RecycleRecordTests
{
    private const string Original = @"D:\Dokumente\Rechnung März.pdf";

    private static byte[] Record(long version, long size, params byte[][] rest) =>
        [.. BitConverter.GetBytes(version), .. BitConverter.GetBytes(size), .. BitConverter.GetBytes(133_000_000_000_000_000L), .. rest.SelectMany(b => b)];

    private static byte[] Text(string text) => Encoding.Unicode.GetBytes(text);

    [Fact]
    public void Windows10() =>
        Assert.Equal(new RecycleRecord(42, Original), RecycleRecord.Parse(Record(2, 42, BitConverter.GetBytes(Original.Length + 1), Text(Original + "\0"))));

    [Fact]
    public void Windows7() =>
        Assert.Equal(new RecycleRecord(42, Original), RecycleRecord.Parse(Record(1, 42, Text(Original.PadRight(260, '\0')))));

    [Fact]
    public void AnythingElseIsIgnored()
    {
        Assert.Null(RecycleRecord.Parse([]));
        Assert.Null(RecycleRecord.Parse(new byte[24]));
        Assert.Null(RecycleRecord.Parse(Record(3, 42, Text(Original))));
        Assert.Null(RecycleRecord.Parse(Record(2, 42)));
        Assert.Null(RecycleRecord.Parse(Record(2, 42, BitConverter.GetBytes(int.MaxValue), Text(Original))));
        Assert.Null(RecycleRecord.Parse(Record(2, 42, BitConverter.GetBytes(-1), Text(Original))));
    }
}
