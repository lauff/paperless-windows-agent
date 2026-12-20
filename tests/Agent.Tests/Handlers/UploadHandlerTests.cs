using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using PaperlessAgent.Core.Handlers;
using PaperlessAgent.Core.Platform;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Handlers;

/// <summary>Deterministic checks of the upload handler without a socket.</summary>
public sealed class UploadHandlerTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task DataBeyondTheGrantedCreditAbortsTheUpload()
    {
        var target = _dir.Combine("target");
        Directory.CreateDirectory(target);
        var handler = new UploadHandler(new Target(target), new NullFileIdentityProvider(), new Disk(long.MaxValue / 4));
        var data = new byte[(ProtocolLimits.InitialCredit / ProtocolLimits.MaxChunkPayload + 1) * ProtocolLimits.MaxChunkPayload];
        Random.Shared.NextBytes(data);

        // Before the handler reads anything, the "server" pushes more than the initial credit.
        var sender = new RecordingSender(onReady: streamId =>
        {
            uint seq = 0;
            for (var offset = 0; offset < data.Length; offset += ProtocolLimits.MaxChunkPayload)
            {
                var frame = new byte[ProtocolLimits.BinaryHeaderSize + ProtocolLimits.MaxChunkPayload];
                BinaryFrame.Write(frame, streamId, seq++, data.AsSpan(offset, ProtocolLimits.MaxChunkPayload));
                Assert.True(handler.OnBinary(frame));
            }
        });

        await handler.HandleAsync(Request(), Body(data), sender, CancellationToken.None);

        var error = sender.Messages.Single(m => m.Type == MessageType.Error);
        Assert.Equal(ErrorCode.InvalidRequest, ((ErrorBody)error.Body).Code);
        Assert.Contains("credit", ((ErrorBody)error.Body).Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFileSystemEntries(target));
        Assert.Equal(0, handler.ActiveUploads);
    }

    [Fact]
    public void FramesOfUnknownStreamsAreNotClaimed()
    {
        var handler = new UploadHandler(new Target(null), new NullFileIdentityProvider());
        var frame = new byte[ProtocolLimits.BinaryHeaderSize + 1];
        BinaryFrame.Write(frame, Guid.NewGuid(), 0, [1]);

        Assert.False(handler.OnBinary(frame));
        Assert.False(handler.OnBinary([1, 2, 3]));
        Assert.False(handler.OnCancel(new StreamCancelBody { StreamId = Guid.NewGuid().ToString() }));
        Assert.False(handler.OnCancel(new StreamCancelBody { StreamId = "not-a-guid" }));
        using var doc = JsonDocument.Parse("""{"bytes":1}""");
        Assert.False(handler.OnStreamEnd(new Envelope { Type = MessageType.StreamEnd, Id = "x", ReplyTo = "nobody", Body = doc.RootElement.Clone() }));
    }

    [Theory]
    [InlineData(-1, "0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData(1, "00")]
    [InlineData(1, "zz00000000000000000000000000000000000000000000000000000000000000")]
    [InlineData(1, null)]
    public async Task InvalidSizeOrHashIsRefused(long size, string? sha)
    {
        var target = _dir.Combine("t2");
        Directory.CreateDirectory(target);
        var handler = new UploadHandler(new Target(target), new NullFileIdentityProvider());
        var sender = new RecordingSender();

        await handler.HandleAsync(Request(), new UploadRequest { ShareId = "s-1", Folder = "/", Name = "x.pdf", Size = size, Sha256 = sha }, sender, CancellationToken.None);

        Assert.Equal(ErrorCode.InvalidRequest, ((ErrorBody)sender.Messages.Single().Body).Code);
        Assert.Empty(Directory.GetFileSystemEntries(target));
    }

    [Fact]
    public void DriveDiskSpaceReportsTheVolume()
    {
        Assert.True(new DriveDiskSpace().GetAvailableBytes(_dir.Path) > 0);
    }

    private static Envelope Request()
    {
        using var doc = JsonDocument.Parse("{}");
        return new Envelope { Type = MessageType.Upload, Id = Guid.NewGuid().ToString(), Body = doc.RootElement.Clone() };
    }

    private static UploadRequest Body(byte[] data) => new()
    {
        ShareId = "s-1",
        Folder = "/",
        Name = "x.pdf",
        Size = data.Length,
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(data)),
    };

    private sealed class Target(string? path) : IUploadShares
    {
        public (UploadAccess Access, string? Root) GetUploadShare(string shareId) =>
            path is null ? (UploadAccess.UnknownShare, null) : (UploadAccess.Allowed, path);
    }

    private sealed class Disk(long available) : IDiskSpace
    {
        public long? GetAvailableBytes(string folder) => available;
    }

    private sealed record Sent(string Type, object Body, string? ReplyTo);

    private sealed class RecordingSender(Action<Guid>? onReady = null) : IProtocolSender
    {
        public ConcurrentQueue<Sent> Messages { get; } = new();

        public Task SendAsync<T>(string type, T body, JsonTypeInfo<T> typeInfo, string? replyTo = null, string? id = null, CancellationToken cancellationToken = default)
        {
            Messages.Enqueue(new Sent(type, body!, replyTo));
            if (type == MessageType.UploadReady && body is UploadReadyBody ready)
            {
                onReady?.Invoke(Guid.Parse(ready.StreamId));
            }

            return Task.CompletedTask;
        }

        public Task SendBinaryAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
