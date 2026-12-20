using System.Text.Json.Serialization.Metadata;
using PaperlessAgent.Core.Protocol;

namespace PaperlessAgent.Core.Handlers;

/// <summary>Sends protocol frames on the current connection.</summary>
public interface IProtocolSender
{
    Task SendAsync<T>(string type, T body, JsonTypeInfo<T> typeInfo, string? replyTo = null, string? id = null, CancellationToken cancellationToken = default);

    Task SendBinaryAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken = default);
}

public static class ProtocolSenderExtensions
{
    public static Task SendErrorAsync(this IProtocolSender sender, string replyTo, string code, string? message = null, int? retryAfter = null, CancellationToken cancellationToken = default) =>
        sender.SendAsync(
            MessageType.Error,
            new ErrorBody { Code = code, Message = message, RetryAfter = retryAfter },
            ProtocolJsonContext.Default.ErrorBody,
            replyTo,
            cancellationToken: cancellationToken);
}
