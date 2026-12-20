using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using PaperlessAgent.Core.Handlers;
using PaperlessAgent.Core.Protocol;

namespace PaperlessAgent.Core.Connection;

/// <summary>A received frame: either an envelope (text) or a binary chunk.</summary>
public sealed record Frame(Envelope? Message, byte[]? Binary);

/// <summary>Thrown for frames that violate the protocol (size, JSON).</summary>
public sealed class ProtocolViolationException(string message) : Exception(message);

/// <summary>
/// Framing over a <see cref="WebSocket"/>: JSON envelopes in text frames, chunks in binary
/// frames, size limits enforced, sends serialized (one writer at a time).
/// </summary>
public sealed class WebSocketChannel : IProtocolSender, IAsyncDisposable
{
    private readonly WebSocket _socket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public WebSocketChannel(WebSocket socket) => _socket = socket;

    public WebSocket Socket => _socket;

    public async Task SendAsync<T>(string type, T body, JsonTypeInfo<T> typeInfo, string? replyTo = null, string? id = null, CancellationToken cancellationToken = default)
    {
        var envelope = new Envelope
        {
            Type = type,
            Id = id ?? Envelope.NewId(),
            ReplyTo = replyTo,
            Body = JsonSerializer.SerializeToElement(body, typeInfo),
        };
        await SendEnvelopeAsync(envelope, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendEnvelopeAsync(Envelope envelope, CancellationToken cancellationToken = default)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, ProtocolJsonContext.Default.Envelope);
        if (bytes.Length > ProtocolLimits.MaxTextFrameBytes)
        {
            throw new ProtocolViolationException("Outgoing message exceeds 1 MiB.");
        }

        await SendRawAsync(bytes, WebSocketMessageType.Text, cancellationToken).ConfigureAwait(false);
    }

    public Task SendBinaryAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken = default) =>
        SendRawAsync(frame, WebSocketMessageType.Binary, cancellationToken);

    private async Task SendRawAsync(ReadOnlyMemory<byte> data, WebSocketMessageType type, CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _socket.SendAsync(data, type, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Receives the next frame, or null when the peer closed the connection.</summary>
    public async Task<Frame?> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            using var message = new MemoryStream();
            while (true)
            {
                var result = await _socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                message.Write(buffer, 0, result.Count);
                var limit = result.MessageType == WebSocketMessageType.Text
                    ? ProtocolLimits.MaxTextFrameBytes
                    : ProtocolLimits.BinaryHeaderSize + ProtocolLimits.MaxChunkPayload;
                if (message.Length > limit)
                {
                    throw new ProtocolViolationException($"{result.MessageType} frame exceeds {limit} bytes.");
                }

                if (!result.EndOfMessage)
                {
                    continue;
                }

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    return new Frame(null, message.ToArray());
                }

                try
                {
                    var envelope = JsonSerializer.Deserialize(message.GetBuffer().AsSpan(0, (int)message.Length), ProtocolJsonContext.Default.Envelope);
                    if (envelope is null || string.IsNullOrEmpty(envelope.Type) || string.IsNullOrEmpty(envelope.Id))
                    {
                        throw new ProtocolViolationException("Envelope without type or id.");
                    }

                    return new Frame(envelope, null);
                }
                catch (JsonException ex)
                {
                    throw new ProtocolViolationException("Malformed JSON: " + ex.Message);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task CloseAsync(WebSocketCloseStatus status, string description, CancellationToken cancellationToken = default)
    {
        if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                await _socket.CloseOutputAsync(status, description, cancellationToken).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _socket.Dispose();
        _sendLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
