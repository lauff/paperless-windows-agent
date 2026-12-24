using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaperlessAgent.Core.Configuration;
using PaperlessAgent.Core.Engine;
using PaperlessAgent.Core.Protocol;
using PaperlessAgent.MockServer;
using PaperlessAgent.Tests.Support;

namespace PaperlessAgent.Tests.Conformance;

/// <summary>
/// Replays a conformance fixture (<c>conformance/v1/*.json</c>) against the real agent engine,
/// with the mock server playing Paperless. The format is described in <c>conformance/README.md</c>.
/// </summary>
public static class ConformanceRunner
{
    public static string FixtureDirectory => Path.Combine(AppContext.BaseDirectory, "conformance", "v1");

    public static IEnumerable<string> FixtureNames() =>
        Directory.EnumerateFiles(FixtureDirectory, "*.json").Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal)!;

    public static JsonObject Load(string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(FixtureDirectory, name + ".json")))!.AsObject();

    private static readonly HashSet<string> FixtureKeys = ["description", "share", "hello", "steps"];

    private static readonly HashSet<string> StepKeys =
    [
        "name", "wait_for_hashes", "write", "delete", "set_mode", "send", "download", "upload",
        "expect", "expect_unsolicited", "expect_file", "expect_no_file", "capture",
    ];

    /// <summary>Rejects unknown keys so a typo cannot silently skip a check.</summary>
    public static void Validate(JsonObject fixture)
    {
        Assert.All(fixture, p => Assert.Contains(p.Key, FixtureKeys));
        Assert.All(fixture["steps"]?.AsArray() ?? [], step =>
        {
            var keys = step!.AsObject().Select(p => p.Key).ToList();
            Assert.All(keys, key => Assert.Contains(key, StepKeys));
            Assert.True(keys.Count(k => k is "send" or "download" or "upload") <= 1, "A step has at most one of send, download, upload.");
        });
    }

    public static async Task RunAsync(JsonObject fixture)
    {
        Validate(fixture);
        var share = fixture["share"]?.AsObject() ?? [];
        await using var f = await EngineFixture.StartAsync(beforeStart: fx =>
        {
            foreach (var (path, content) in share["files"]?.AsObject() ?? [])
            {
                fx.Write(path, content!.GetValue<string>());
            }
        });
        var c = await f.ConnectedAsync();
        var variables = new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
        {
            ["share"] = JsonValue.Create(f.ShareId),
        };

        if (share["mode"] is { } initialMode)
        {
            await f.Engine.SetModeAsync(f.ShareId, Mode(initialMode));
            await c.WaitForAsync(MessageType.SharesChanged);
        }

        if (share["trash_folder"]?.GetValue<bool>() == true)
        {
            Assert.Equal(TrashFolderProblem.None, await f.Engine.SetTrashFolderAsync(Path.Combine(f.DataDirectory, "Trash")));
            await c.WaitForAsync(MessageType.SharesChanged);
        }

        if (fixture["hello"] is { } helloPattern)
        {
            Check("hello", Substitute(helloPattern, variables), ToNode(c.HelloMessage!));
        }

        var steps = fixture["steps"]?.AsArray() ?? [];
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i]!.AsObject();
            var label = $"step {i + 1}" + (step["name"] is { } n ? $" ({n})" : string.Empty);
            JsonNode? actual = null;

            if (step["wait_for_hashes"]?.GetValue<bool>() == true)
            {
                await EngineFixture.WaitUntilAsync(() => f.Engine.Index.Database.CountFilesWithoutHashes() == 0, because: $"{label}: hashes not computed");
            }

            if (step["write"] is JsonObject write)
            {
                f.Write(Text(write["path"], variables), Text(write["content"], variables));
            }

            if (step["delete"] is { } delete)
            {
                File.Delete(f.Native(Text(delete, variables)));
            }

            if (step["set_mode"] is { } mode)
            {
                await f.Engine.SetModeAsync(f.ShareId, Mode(mode));
                await c.WaitForAsync(MessageType.SharesChanged);
            }

            if (step["send"] is JsonObject send)
            {
                var message = Substitute(send, variables)!.AsObject();
                var reply = await c.RequestRawAsync(message["type"]!.GetValue<string>(), message["body"]?.ToJsonString() ?? "{}");
                actual = ToNode(reply);
            }
            else if (step["download"] is JsonObject download)
            {
                var d = Substitute(download, variables)!.AsObject();
                var range = d["range"] is JsonObject r ? new ByteRange { Start = r["start"]!.GetValue<long>(), End = r["end"]?.GetValue<long>() } : null;
                var result = await c.DownloadAsync(Text(d["share_id"], variables, f.ShareId), Text(d["path"], variables), d["file_id"]?.GetValue<string>(), range);
                actual = new JsonObject
                {
                    ["stream_start"] = result.Start is null ? null : JsonSerializer.SerializeToNode(result.Start, ProtocolJsonContext.Default.StreamStartBody),
                    ["content"] = result.Error is null ? Encoding.UTF8.GetString(result.Data) : null,
                    ["stream_end"] = result.End is null ? null : JsonSerializer.SerializeToNode(result.End, ProtocolJsonContext.Default.StreamEndBody),
                    ["error"] = result.Error is null ? null : JsonSerializer.SerializeToNode(result.Error, ProtocolJsonContext.Default.ErrorBody),
                };
            }
            else if (step["upload"] is JsonObject upload)
            {
                var u = Substitute(upload, variables)!.AsObject();
                var outcome = await c.UploadAsync(
                    Text(u["share_id"], variables, f.ShareId),
                    Text(u["folder"], variables),
                    Text(u["name"], variables),
                    Encoding.UTF8.GetBytes(Text(u["content"], variables)));
                actual = new JsonObject
                {
                    ["upload_ready"] = outcome.Ready is null ? null : JsonSerializer.SerializeToNode(outcome.Ready, ProtocolJsonContext.Default.UploadReadyBody),
                    ["upload_result"] = outcome.Result is null ? null : JsonSerializer.SerializeToNode(outcome.Result, ProtocolJsonContext.Default.UploadResultBody),
                    ["error"] = outcome.Error is null ? null : JsonSerializer.SerializeToNode(outcome.Error, ProtocolJsonContext.Default.ErrorBody),
                };
            }

            if (step["expect"] is { } expect)
            {
                Assert.True(actual is not null, $"{label}: 'expect' needs a send, download or upload");
                Check(label, Substitute(expect, variables), actual);
            }

            if (step["expect_unsolicited"] is JsonObject unsolicited)
            {
                var pattern = Substitute(unsolicited, variables);
                var type = pattern!["type"]!.GetValue<string>();
                var message = await c.WaitForAsync(type, m => JsonPattern.Match(pattern, ToNode(m)) is null);
                actual = ToNode(message);
            }

            if (step["expect_file"] is JsonObject file)
            {
                var path = f.Native(Text(file["path"], variables));
                Assert.True(File.Exists(path), $"{label}: expected file {file["path"]} in the share");
                if (file["content"] is { } content)
                {
                    Assert.Equal(Text(content, variables), await File.ReadAllTextAsync(path));
                }
            }

            if (step["expect_no_file"] is { } missing)
            {
                Assert.False(File.Exists(f.Native(Text(missing, variables))), $"{label}: {missing} is still in the share");
            }

            foreach (var (name, selector) in step["capture"]?.AsObject() ?? [])
            {
                variables[name] = JsonPattern.Select(actual, selector!.GetValue<string>())?.DeepClone();
            }
        }

        foreach (var (path, content) in share["files"]?.AsObject() ?? [])
        {
            // The content of a file never changes.
            var native = f.Native(path);
            var written = steps.Any(s => s!["write"]?["path"]?.GetValue<string>() == path);
            if (File.Exists(native) && !written)
            {
                Assert.Equal(content!.GetValue<string>(), await File.ReadAllTextAsync(native));
            }
        }
    }

    private static ShareMode Mode(JsonNode node) =>
        ShareModes.Parse(node.GetValue<string>()) ?? throw new FormatException($"Unknown mode {node}.");

    private static void Check(string label, JsonNode? pattern, JsonNode? actual)
    {
        if (JsonPattern.Match(pattern, actual) is { } error)
        {
            Assert.Fail($"{label}: {error}\nactual: {actual?.ToJsonString()}");
        }
    }

    private static JsonNode? Substitute(JsonNode? node, Dictionary<string, JsonNode?> variables) => JsonPattern.Substitute(node, variables);

    private static string Text(JsonNode? node, Dictionary<string, JsonNode?> variables, string? fallback = null) =>
        Substitute(node, variables)?.GetValue<string>() ?? fallback ?? throw new FormatException("Missing value in fixture.");

    private static JsonNode ToNode(Envelope envelope) => new JsonObject
    {
        ["v"] = envelope.Version,
        ["type"] = envelope.Type,
        ["id"] = envelope.Id,
        ["reply_to"] = envelope.ReplyTo,
        ["body"] = JsonNode.Parse(envelope.Body.GetRawText()),
    };
}
