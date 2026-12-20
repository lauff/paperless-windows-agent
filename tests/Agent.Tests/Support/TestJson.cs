using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace PaperlessAgent.Tests.Support;

public static class TestJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.General) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    public static JsonTypeInfo<JsonElement> Element { get; } = (JsonTypeInfo<JsonElement>)Options.GetTypeInfo(typeof(JsonElement));
}
