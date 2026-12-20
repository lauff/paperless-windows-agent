using System.Text.Json.Serialization;

namespace PaperlessAgent.Core.Protocol;

/// <summary>Source-generated JSON metadata for protocol messages.</summary>
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(Item))]
[JsonSerializable(typeof(Change))]
[JsonSerializable(typeof(Share))]
public sealed partial class ProtocolJsonContext : JsonSerializerContext;
