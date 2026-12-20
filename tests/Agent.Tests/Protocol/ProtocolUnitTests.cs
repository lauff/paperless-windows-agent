using System.Text.Json;
using PaperlessAgent.Core.Connection;
using PaperlessAgent.Core.Handlers;
using PaperlessAgent.Core.Protocol;

namespace PaperlessAgent.Tests.Protocol;

public class BinaryFrameTests
{
    [Fact]
    public void RoundTripUsesBigEndianHeader()
    {
        var id = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var buffer = new byte[20 + 3];
        var n = BinaryFrame.Write(buffer, id, 0x01020304, [9, 8, 7]);

        Assert.Equal(23, n);
        Assert.Equal(Convert.FromHexString("00112233445566778899AABBCCDDEEFF"), buffer[..16]);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, buffer[16..20]);
        Assert.True(BinaryFrame.TryRead(buffer, out var readId, out var seq, out var payload));
        Assert.Equal(id, readId);
        Assert.Equal(0x01020304u, seq);
        Assert.Equal(new byte[] { 9, 8, 7 }, payload.ToArray());
    }

    [Fact]
    public void RejectsOversizedPayload() =>
        Assert.Throws<ArgumentException>(() => BinaryFrame.Write(new byte[300_000], Guid.NewGuid(), 0, new byte[ProtocolLimits.MaxChunkPayload + 1]));

    [Theory]
    [InlineData(0)]
    [InlineData(19)]
    public void RejectsShortFrames(int length) => Assert.False(BinaryFrame.TryRead(new byte[length], out _, out _, out _));

    [Fact]
    public void RejectsTooLongFrames() =>
        Assert.False(BinaryFrame.TryRead(new byte[20 + ProtocolLimits.MaxChunkPayload + 1], out _, out _, out _));
}

public class EnvelopeTests
{
    [Fact]
    public void SerializesSnakeCaseEnvelope()
    {
        var envelope = new Envelope
        {
            Type = MessageType.Heartbeat,
            Id = "1",
            Body = JsonSerializer.SerializeToElement(new HeartbeatBody { HashingPending = 120 }, ProtocolJsonContext.Default.HeartbeatBody),
        };

        var json = JsonSerializer.Serialize(envelope, ProtocolJsonContext.Default.Envelope);

        Assert.Equal("""{"v":1,"type":"heartbeat","id":"1","reply_to":null,"body":{"queued_changes":0,"hashing_pending":120,"paused":false}}""", json);
    }

    [Fact]
    public void IgnoresUnknownFields()
    {
        var json = """{"v":1,"type":"welcome","id":"x","reply_to":"y","future":true,"body":{"protocol":1,"server_version":"3.6.2-fork.1","heartbeat_interval":30,"shares":[{"share_id":"s-1","state":"enabled","drive_id":12,"extra":1}],"hints":{"s-1":{"exclude":["**/*.mp4"]}},"new_field":{}}}""";

        var envelope = JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.Envelope)!;
        var welcome = envelope.Body.Deserialize(ProtocolJsonContext.Default.WelcomeBody)!;

        Assert.Equal("y", envelope.ReplyTo);
        Assert.Equal(30, welcome.HeartbeatInterval);
        Assert.Equal(12, welcome.Shares![0].DriveId);
        Assert.Equal(["**/*.mp4"], welcome.Hints!["s-1"].Exclude);
    }

    [Fact]
    public void ChangeOmitsOldPathUnlessMoved()
    {
        var created = new Change { Kind = ChangeKind.Created, Item = new Item { Path = "/a" } };
        var moved = created with { Kind = ChangeKind.Moved, OldPath = "/b" };

        Assert.DoesNotContain("old_path", JsonSerializer.Serialize(created, ProtocolJsonContext.Default.Change), StringComparison.Ordinal);
        Assert.Contains("\"old_path\":\"/b\"", JsonSerializer.Serialize(moved, ProtocolJsonContext.Default.Change), StringComparison.Ordinal);
    }

    [Fact]
    public void ItemMatchesProtocolExampleShape()
    {
        var item = new Item
        {
            FileId = "a3f2:0000000000012ab4",
            Path = "/Finance/2024/invoice.pdf",
            Size = 183422,
            Modified = DateTimeOffset.Parse("2024-03-01T10:22:31.120Z", System.Globalization.CultureInfo.InvariantCulture),
            Attributes = ["readonly"],
        };

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(item, ProtocolJsonContext.Default.Item));
        var names = doc.RootElement.EnumerateObject().Select(p => p.Name).ToList();
        Assert.Equal(["file_id", "path", "size", "modified", "created", "sha256", "quick_xor_hash", "attributes"], names);
    }
}

public class BackoffTests
{
    [Fact]
    public void GrowsExponentiallyWithJitterAndCapsAtFiveMinutes()
    {
        var backoff = new Backoff(random: new Random(1));
        var delays = Enumerable.Range(0, 15).Select(_ => backoff.Next()).ToList();

        Assert.InRange(delays[0], TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1));
        Assert.InRange(delays[3], TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8));
        Assert.All(delays, d => Assert.True(d <= TimeSpan.FromMinutes(5)));
        Assert.InRange(delays[^1], TimeSpan.FromMinutes(2.5), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void ResetStartsOver()
    {
        var backoff = new Backoff(random: new Random(2));
        for (var i = 0; i < 6; i++)
        {
            backoff.Next();
        }

        backoff.Reset();
        Assert.True(backoff.Next() <= TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void MinimumIsHonored() =>
        Assert.True(new Backoff().Next(TimeSpan.FromMinutes(1)) >= TimeSpan.FromMinutes(1));
}

public class CreditGateTests
{
    [Fact]
    public async Task TakesAtMostTheGrantedCredit()
    {
        var gate = new CreditGate(100);
        Assert.Equal(60, await gate.TakeAsync(60, CancellationToken.None));
        Assert.Equal(40, await gate.TakeAsync(60, CancellationToken.None));
        Assert.Equal(0, gate.Available);
    }

    [Fact]
    public async Task WaitsForCredit()
    {
        var gate = new CreditGate(0);
        var take = gate.TakeAsync(10, CancellationToken.None);
        await Task.Delay(50);
        Assert.False(take.IsCompleted);

        gate.Grant(5);
        Assert.Equal(5, await take.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task CancellationEndsTheWait()
    {
        var gate = new CreditGate(0);
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gate.TakeAsync(1, cts.Token));
    }

    [Fact]
    public void NonPositiveGrantsAreIgnored()
    {
        var gate = new CreditGate(10);
        gate.Grant(-5);
        gate.Grant(0);
        Assert.Equal(10, gate.Available);
    }
}

public class TlsValidationTests
{
    [Theory]
    [InlineData("wss://paperless.example.com/ws/sources/agent/", true)]
    [InlineData("https://paperless.example.com/", true)]
    [InlineData("ws://localhost:8000/ws/sources/agent/", true)]
    [InlineData("ws://127.0.0.1:8000/", true)]
    [InlineData("ws://paperless.example.com/", false)]
    [InlineData("http://192.168.1.10/", false)]
    [InlineData("ftp://localhost/", false)]
    public void OnlyTlsOrLoopback(string url, bool allowed) =>
        Assert.Equal(allowed, TlsValidation.IsAllowedScheme(new Uri(url)));

    [Fact]
    public void NoErrorsIsValidAndNameMismatchNeverIs()
    {
        Assert.True(TlsValidation.Validate(null, System.Net.Security.SslPolicyErrors.None, null));
        Assert.False(TlsValidation.Validate(null, System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch, null));
        Assert.False(TlsValidation.Validate(null, System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors, null));
    }
}
