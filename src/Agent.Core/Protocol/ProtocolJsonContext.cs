using System.Text.Json.Serialization;

namespace PaperlessAgent.Core.Protocol;

/// <summary>Source-generated JSON metadata for protocol messages.</summary>
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(Item))]
[JsonSerializable(typeof(Change))]
[JsonSerializable(typeof(Share))]
[JsonSerializable(typeof(Envelope))]
[JsonSerializable(typeof(HelloBody))]
[JsonSerializable(typeof(WelcomeBody))]
[JsonSerializable(typeof(SharesChangedBody))]
[JsonSerializable(typeof(HeartbeatBody))]
[JsonSerializable(typeof(ChangesAvailableBody))]
[JsonSerializable(typeof(ListRequest))]
[JsonSerializable(typeof(ListResultBody))]
[JsonSerializable(typeof(ChangesRequest))]
[JsonSerializable(typeof(ChangesResultBody))]
[JsonSerializable(typeof(StatRequest))]
[JsonSerializable(typeof(StatResultBody))]
[JsonSerializable(typeof(DownloadRequest))]
[JsonSerializable(typeof(StreamStartBody))]
[JsonSerializable(typeof(StreamEndBody))]
[JsonSerializable(typeof(UploadRequest))]
[JsonSerializable(typeof(UploadReadyBody))]
[JsonSerializable(typeof(UploadResultBody))]
[JsonSerializable(typeof(StreamCreditBody))]
[JsonSerializable(typeof(StreamCancelBody))]
[JsonSerializable(typeof(ErrorBody))]
[JsonSerializable(typeof(EmptyBody))]
public sealed partial class ProtocolJsonContext : JsonSerializerContext;
