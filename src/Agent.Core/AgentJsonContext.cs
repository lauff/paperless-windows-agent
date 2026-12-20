using System.Text.Json.Serialization;
using PaperlessAgent.Core.Configuration;

namespace PaperlessAgent.Core;

/// <summary>Source-generated JSON metadata for local files (settings).</summary>
[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(AgentSettings))]
internal sealed partial class AgentJsonContext : JsonSerializerContext;
