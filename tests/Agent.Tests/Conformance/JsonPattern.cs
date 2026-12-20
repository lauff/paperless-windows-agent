using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PaperlessAgent.Tests.Conformance;

/// <summary>
/// Matches JSON values against the patterns of the conformance fixtures (see
/// <c>conformance/README.md</c>). Objects match as subsets (extra keys are allowed so the
/// protocol can grow), arrays element by element unless an array operator is used.
/// </summary>
public static partial class JsonPattern
{
    /// <summary>Returns null on a match, otherwise a description of the first mismatch.</summary>
    public static string? Match(JsonNode? pattern, JsonNode? actual, string path = "$")
    {
        switch (pattern)
        {
            case null:
                return actual is null ? null : $"{path}: expected null, got {Show(actual)}";
            case JsonObject operators when IsOperatorObject(operators):
                return MatchOperators(operators, actual, path);
            case JsonObject expected:
                if (actual is not JsonObject obj)
                {
                    return $"{path}: expected an object, got {Show(actual)}";
                }

                foreach (var (key, value) in expected)
                {
                    var present = obj.TryGetPropertyValue(key, out var child);
                    if (value is JsonValue v && v.TryGetValue<string>(out var s) && s == "$absent")
                    {
                        if (present && child is not null)
                        {
                            return $"{path}.{key}: expected absent, got {Show(child)}";
                        }

                        continue;
                    }

                    if (!present)
                    {
                        return $"{path}.{key}: missing";
                    }

                    if (Match(value, child, $"{path}.{key}") is { } error)
                    {
                        return error;
                    }
                }

                return null;
            case JsonArray expectedItems:
                if (actual is not JsonArray items)
                {
                    return $"{path}: expected an array, got {Show(actual)}";
                }

                if (items.Count != expectedItems.Count)
                {
                    return $"{path}: expected {expectedItems.Count} elements, got {items.Count}";
                }

                for (var i = 0; i < items.Count; i++)
                {
                    if (Match(expectedItems[i], items[i], $"{path}[{i}]") is { } error)
                    {
                        return error;
                    }
                }

                return null;
            case JsonValue value when value.TryGetValue<string>(out var text) && text.StartsWith('$') && !text.StartsWith("${", StringComparison.Ordinal):
                return MatchKeyword(text, actual, path);
            default:
                return JsonNode.DeepEquals(pattern, actual) || NumbersEqual(pattern, actual)
                    ? null
                    : $"{path}: expected {Show(pattern)}, got {Show(actual)}";
        }
    }

    /// <summary>Replaces <c>${name}</c> in strings; a string that is exactly one variable takes the variable's JSON type.</summary>
    public static JsonNode? Substitute(JsonNode? node, IReadOnlyDictionary<string, JsonNode?> variables)
    {
        switch (node)
        {
            case JsonObject obj:
                var copy = new JsonObject();
                foreach (var (key, value) in obj)
                {
                    copy[key] = Substitute(value, variables);
                }

                return copy;
            case JsonArray array:
                return new JsonArray([.. array.Select(item => Substitute(item, variables))]);
            case JsonValue value when value.TryGetValue<string>(out var text) && text.Contains("${", StringComparison.Ordinal):
                var whole = WholeVariable().Match(text);
                if (whole.Success)
                {
                    return Lookup(variables, whole.Groups[1].Value)?.DeepClone();
                }

                return JsonValue.Create(Variable().Replace(text, m => Lookup(variables, m.Groups[1].Value) switch
                {
                    JsonValue v when v.TryGetValue<string>(out var s) => s,
                    var other => other?.ToJsonString() ?? "null",
                }));
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>Selects a value by a dotted path such as <c>body.items.0.file_id</c>.</summary>
    public static JsonNode? Select(JsonNode? node, string dottedPath)
    {
        foreach (var part in dottedPath.Split('.'))
        {
            node = node switch
            {
                JsonObject obj => obj.TryGetPropertyValue(part, out var child) ? child : throw new KeyNotFoundException($"'{part}' not found in {dottedPath}"),
                JsonArray array when int.TryParse(part, CultureInfo.InvariantCulture, out var index) && index < array.Count => array[index],
                _ => throw new KeyNotFoundException($"'{part}' not found in {dottedPath}"),
            };
        }

        return node;
    }

    private static JsonNode? Lookup(IReadOnlyDictionary<string, JsonNode?> variables, string name) =>
        variables.TryGetValue(name, out var value) ? value : throw new KeyNotFoundException($"Unknown fixture variable '{name}'.");

    private static bool IsOperatorObject(JsonObject obj) => obj.Count > 0 && obj.All(p => p.Key.StartsWith('$'));

    private static string? MatchOperators(JsonObject operators, JsonNode? actual, string path)
    {
        foreach (var (op, argument) in operators)
        {
            var error = op switch
            {
                "$length" => actual is JsonArray a
                    ? a.Count == argument!.GetValue<int>() ? null : $"{path}: expected {argument} elements, got {a.Count}"
                    : $"{path}: expected an array, got {Show(actual)}",
                "$min_length" => actual is JsonArray a
                    ? a.Count >= argument!.GetValue<int>() ? null : $"{path}: expected at least {argument} elements, got {a.Count}"
                    : $"{path}: expected an array, got {Show(actual)}",
                "$contains" => Contains(argument as JsonArray ?? throw new FormatException("$contains needs an array"), actual, path),
                "$not_contains" => NotContains(argument as JsonArray ?? throw new FormatException("$not_contains needs an array"), actual, path),
                "$one_of" => (argument as JsonArray ?? throw new FormatException("$one_of needs an array")).Any(p => Match(p, actual, path) is null)
                    ? null
                    : $"{path}: {Show(actual)} matches none of {argument!.ToJsonString()}",
                "$gte" => actual is JsonValue v && v.TryGetValue<double>(out var d)
                    ? d >= argument!.GetValue<double>() ? null : $"{path}: expected >= {argument}, got {d}"
                    : $"{path}: expected a number, got {Show(actual)}",
                _ => throw new FormatException($"Unknown pattern operator '{op}' at {path}."),
            };
            if (error is not null)
            {
                return error;
            }
        }

        return null;
    }

    private static string? Contains(JsonArray patterns, JsonNode? actual, string path)
    {
        if (actual is not JsonArray items)
        {
            return $"{path}: expected an array, got {Show(actual)}";
        }

        foreach (var pattern in patterns)
        {
            if (!items.Any(item => Match(pattern, item, path) is null))
            {
                return $"{path}: no element matches {pattern?.ToJsonString()}; elements: {Show(actual)}";
            }
        }

        return null;
    }

    private static string? NotContains(JsonArray patterns, JsonNode? actual, string path)
    {
        if (actual is not JsonArray items)
        {
            return $"{path}: expected an array, got {Show(actual)}";
        }

        foreach (var pattern in patterns)
        {
            if (items.FirstOrDefault(item => Match(pattern, item, path) is null) is { } hit)
            {
                return $"{path}: unexpected element {Show(hit)} matches {pattern?.ToJsonString()}";
            }
        }

        return null;
    }

    private static string? MatchKeyword(string keyword, JsonNode? actual, string path)
    {
        if (keyword.StartsWith("$$", StringComparison.Ordinal))
        {
            // "$$text" is the literal string "$text".
            return actual is JsonValue v && v.TryGetValue<string>(out var s) && s == keyword[1..]
                ? null
                : $"{path}: expected \"{keyword[1..]}\", got {Show(actual)}";
        }

        var kind = actual?.GetValueKind();
        var ok = keyword switch
        {
            "$any" => true,
            "$present" => actual is not null,
            "$absent" => actual is null,
            "$string" => kind == JsonValueKind.String,
            "$number" => kind == JsonValueKind.Number,
            "$integer" => kind == JsonValueKind.Number && actual!.GetValue<double>() is var n && n == Math.Floor(n),
            "$bool" => kind is JsonValueKind.True or JsonValueKind.False,
            "$object" => kind == JsonValueKind.Object,
            "$array" => kind == JsonValueKind.Array,
            "$uuid" => kind == JsonValueKind.String && Guid.TryParseExact(actual!.GetValue<string>(), "D", out _),
            "$sha256" => kind == JsonValueKind.String && Sha256().IsMatch(actual!.GetValue<string>()),
            "$datetime" => kind == JsonValueKind.String && DateTimeOffset.TryParse(actual!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _) && actual!.GetValue<string>().Contains('T', StringComparison.Ordinal),
            _ when keyword.StartsWith("$regex:", StringComparison.Ordinal) => kind == JsonValueKind.String && Regex.IsMatch(actual!.GetValue<string>(), keyword["$regex:".Length..], RegexOptions.None, TimeSpan.FromSeconds(1)),
            _ => throw new FormatException($"Unknown pattern keyword '{keyword}' at {path}."),
        };
        return ok ? null : $"{path}: expected {keyword}, got {Show(actual)}";
    }

    private static bool NumbersEqual(JsonNode? a, JsonNode? b) =>
        a is JsonValue x && b is JsonValue y
        && x.GetValueKind() == JsonValueKind.Number && y.GetValueKind() == JsonValueKind.Number
        && x.GetValue<decimal>() == y.GetValue<decimal>();

    private static string Show(JsonNode? node)
    {
        var text = node?.ToJsonString() ?? "null";
        return text.Length > 300 ? text[..300] + "…" : text;
    }

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256();

    [GeneratedRegex(@"^\$\{([a-z0-9_]+)\}$")]
    private static partial Regex WholeVariable();

    [GeneratedRegex(@"\$\{([a-z0-9_]+)\}")]
    private static partial Regex Variable();
}
