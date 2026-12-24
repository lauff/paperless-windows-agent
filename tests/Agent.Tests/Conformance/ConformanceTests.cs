namespace PaperlessAgent.Tests.Conformance;

/// <summary>Runs every fixture in <c>conformance/v1</c> against the agent.</summary>
public sealed class ConformanceTests
{
    public static TheoryData<string> Fixtures() => [.. ConformanceRunner.FixtureNames()];

    [Theory]
    [MemberData(nameof(Fixtures))]
    public async Task FixturePasses(string name) => await ConformanceRunner.RunAsync(ConformanceRunner.Load(name));

    /// <summary>A fixture that expects a different answer must fail: the runner really compares.</summary>
    [Theory]
    [InlineData("07-errors", "outside_share", "access_denied")]
    [InlineData("06-download", "\"bytes\": 3", "\"bytes\": 4")]
    [InlineData("08-upload", "/Inbox/scan (PPL-1).pdf", "/Inbox/scan.pdf")]
    [InlineData("10-move", "/Invoices/2026/invoice.pdf", "/Invoices/invoice.pdf")]
    public async Task ABrokenExpectationFails(string name, string from, string to)
    {
        var text = File.ReadAllText(Path.Combine(ConformanceRunner.FixtureDirectory, name + ".json"));
        Assert.Contains(from, text, StringComparison.Ordinal);
        var fixture = System.Text.Json.Nodes.JsonNode.Parse(text.Replace(from, to, StringComparison.Ordinal))!.AsObject();
        await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() => ConformanceRunner.RunAsync(fixture));
    }

    [Fact]
    public void UnknownStepKeysAreRejected()
    {
        var fixture = System.Text.Json.Nodes.JsonNode.Parse("""{"steps":[{"expcet":{}}]}""")!.AsObject();
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => ConformanceRunner.Validate(fixture));
    }

    [Fact]
    public void FixturesExist() => Assert.True(ConformanceRunner.FixtureNames().Count() >= 5);
}
