using System.Text.Json.Nodes;

namespace PaperlessAgent.Tests.Conformance;

public sealed class JsonPatternTests
{
    private static string? Match(string pattern, string actual) => JsonPattern.Match(JsonNode.Parse(pattern), JsonNode.Parse(actual));

    [Theory]
    [InlineData("1", "1")]
    [InlineData("1", "1.0")]
    [InlineData("\"a\"", "\"a\"")]
    [InlineData("null", "null")]
    [InlineData("{\"a\":1}", "{\"a\":1,\"b\":2}")]
    [InlineData("[1,2]", "[1,2]")]
    [InlineData("\"$any\"", "[1]")]
    [InlineData("\"$string\"", "\"x\"")]
    [InlineData("\"$integer\"", "3")]
    [InlineData("\"$bool\"", "false")]
    [InlineData("\"$uuid\"", "\"7c9e6679-7425-40de-944b-e07fc1f90ae7\"")]
    [InlineData("\"$sha256\"", "\"d7a8fbb307d7809469ca9abcb0082e4f8d5651e46d3cdb762d02d0bf37c9e592\"")]
    [InlineData("\"$datetime\"", "\"2026-12-20T17:54:53.6405686+00:00\"")]
    [InlineData("\"$regex:^j:\"", "\"j:1.2\"")]
    [InlineData("\"$$literal\"", "\"$literal\"")]
    [InlineData("{\"a\":\"$absent\"}", "{}")]
    [InlineData("{\"a\":\"$absent\"}", "{\"a\":null}")]
    [InlineData("{\"$length\":2}", "[1,2]")]
    [InlineData("{\"$min_length\":1}", "[1,2]")]
    [InlineData("{\"$contains\":[{\"k\":2}]}", "[{\"k\":1},{\"k\":2,\"x\":0}]")]
    [InlineData("{\"$not_contains\":[{\"k\":3}]}", "[{\"k\":1}]")]
    [InlineData("{\"$one_of\":[1,\"$string\"]}", "\"x\"")]
    [InlineData("{\"$gte\":2}", "3")]
    public void Matches(string pattern, string actual) => Assert.Null(Match(pattern, actual));

    [Theory]
    [InlineData("1", "2", "$: expected 1")]
    [InlineData("\"a\"", "1", "$: expected \"a\"")]
    [InlineData("{\"a\":1}", "{}", "$.a: missing")]
    [InlineData("{\"a\":{\"b\":1}}", "{\"a\":{\"b\":2}}", "$.a.b")]
    [InlineData("[1,2]", "[1]", "expected 2 elements")]
    [InlineData("[1,2]", "[2,1]", "$[0]")]
    [InlineData("\"$string\"", "1", "expected $string")]
    [InlineData("\"$integer\"", "1.5", "expected $integer")]
    [InlineData("\"$uuid\"", "\"abc\"", "expected $uuid")]
    [InlineData("\"$sha256\"", "\"D7A8\"", "expected $sha256")]
    [InlineData("\"$datetime\"", "\"2026-12-20\"", "expected $datetime")]
    [InlineData("\"$present\"", "null", "expected $present")]
    [InlineData("{\"a\":\"$absent\"}", "{\"a\":1}", "expected absent")]
    [InlineData("{\"$length\":1}", "[1,2]", "expected 1 elements")]
    [InlineData("{\"$contains\":[{\"k\":3}]}", "[{\"k\":1}]", "no element matches")]
    [InlineData("{\"$not_contains\":[{\"k\":1}]}", "[{\"k\":1}]", "unexpected element")]
    [InlineData("{\"$one_of\":[1,2]}", "3", "matches none")]
    public void ReportsMismatches(string pattern, string actual, string expectedError)
    {
        var error = Match(pattern, actual);
        Assert.NotNull(error);
        Assert.Contains(expectedError, error, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownKeywordsAreFixtureErrors()
    {
        Assert.Throws<FormatException>(() => Match("\"$nonsense\"", "1"));
        Assert.Throws<FormatException>(() => Match("{\"$nonsense\":1}", "[]"));
    }

    [Fact]
    public void SubstitutesVariablesWithTheirJsonType()
    {
        var variables = new Dictionary<string, JsonNode?> { ["share"] = JsonValue.Create("s-docs"), ["n"] = JsonValue.Create(3) };
        var result = JsonPattern.Substitute(JsonNode.Parse("""{"a":"${share}","b":"${n}","c":"x-${share}-${n}","d":["${n}"]}"""), variables);
        Assert.Equal("""{"a":"s-docs","b":3,"c":"x-s-docs-3","d":[3]}""", result!.ToJsonString());
        Assert.Throws<KeyNotFoundException>(() => JsonPattern.Substitute(JsonValue.Create("${missing}"), variables));
    }

    [Fact]
    public void SelectsByDottedPath()
    {
        var node = JsonNode.Parse("""{"body":{"items":[{"id":"a"},{"id":"b"}]}}""");
        Assert.Equal("b", JsonPattern.Select(node, "body.items.1.id")!.GetValue<string>());
        Assert.Throws<KeyNotFoundException>(() => JsonPattern.Select(node, "body.missing"));
    }
}
