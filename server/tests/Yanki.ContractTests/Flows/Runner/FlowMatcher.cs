using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Yanki.ContractTests.Flows.Runner;

/// <summary>
/// Placeholders and structural matching of format v2 (docs/protocol.md "Yer tutucular", "M3 ekleri"): producers
/// are replaced before a step runs, in values and in object keys; <c>"…"</c>, <c>{{bind:x}}</c>, <c>{{absent}}</c>,
/// a leading <c>{{unordered}}</c> and the key <c>"{{exact}}": true</c> are matchers. Objects match as subsets
/// (exactly with <c>{{exact}}</c>), arrays by length and order, and an <c>int64</c> written as a string matches
/// the same number written as a number.
/// </summary>
internal static partial class FlowMatcher
{
    public const string Present = "…";
    public const string Absent = "{{absent}}";
    public const string Unordered = "{{unordered}}";

    /// <summary>The key of an expected object that allows no other keys ("M3 ekleri"); not compared itself.</summary>
    public const string Exact = FlowFixtureParser.ExactKey;

    [GeneratedRegex(@"\{\{([^{}]*)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    /// <summary>Replaces every producer in strings and property names; matchers stay.</summary>
    public static JsonElement Resolve(JsonElement value, FlowWorld world, IReadOnlyDictionary<string, string> bindings)
    {
        JsonNode? node = ResolveNode(value, world, bindings);
        return node is null ? JsonSerializer.SerializeToElement<object?>(null) : JsonSerializer.SerializeToElement(node);
    }

    public static string ResolveString(string value, FlowWorld world, IReadOnlyDictionary<string, string> bindings) =>
        Token().Replace(value, match =>
        {
            string[] parts = match.Groups[1].Value.Split(':');
            return parts[0] switch
            {
                "user" => world.Users[parts[1]].ToString("D"),
                "conv" => world.Conversations[parts[1]].ToString("D"),
                "msg" => world.Messages[(parts[1], Seq(parts[2]))].ToString("D"),
                "token" => world.Tokens[parts[1]],
                "team" => world.Teams[parts[1]].ToString("D"),
                "audit" => FlowAudit.Produce(world, parts[1], parts[2], Seq(parts[3]), Seq(parts[4])),
                // A ref bound later in the same unordered step is compared when it is matched.
                "ref" => bindings.TryGetValue(string.Join(':', parts.Skip(1)), out string? bound) ? bound : match.Value,
                _ => match.Value,
            };
        });

    private static long Seq(string text) => long.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Whether <paramref name="actual"/> matches; on success the new bindings are added to <paramref name="bindings"/>.</summary>
    public static bool TryMatch(JsonElement expected, JsonElement actual, Dictionary<string, string> bindings, out string failure)
    {
        var tentative = new Dictionary<string, string>(bindings, StringComparer.Ordinal);
        if (!Match(expected, actual, tentative, "$", out failure))
        {
            return false;
        }

        foreach (KeyValuePair<string, string> pair in tentative)
        {
            bindings[pair.Key] = pair.Value;
        }

        return true;
    }

    /// <summary>
    /// Matches <paramref name="actual"/> against <paramref name="expected"/> in any order, one to one;
    /// backtracking over the (few) frames of an <c>unordered</c> step.
    /// </summary>
    public static bool TryMatchUnordered(IReadOnlyList<JsonElement> expected, IReadOnlyList<JsonElement> actual, Dictionary<string, string> bindings, out string failure)
    {
        failure = string.Empty;
        if (expected.Count != actual.Count)
        {
            failure = $"expected {expected.Count} frames but got {actual.Count}";
            return false;
        }

        var used = new bool[actual.Count];
        if (Assign(0))
        {
            return true;
        }

        failure = "no one-to-one assignment of the frames to the expectations: " + string.Join(" | ", actual.Select(a => a.GetRawText()));
        return false;

        bool Assign(int index)
        {
            if (index == expected.Count)
            {
                return true;
            }

            for (int i = 0; i < actual.Count; i++)
            {
                if (used[i])
                {
                    continue;
                }

                var snapshot = new Dictionary<string, string>(bindings, StringComparer.Ordinal);
                if (TryMatch(expected[index], actual[i], bindings, out _))
                {
                    used[i] = true;
                    if (Assign(index + 1))
                    {
                        return true;
                    }

                    used[i] = false;
                }

                bindings.Clear();
                foreach (KeyValuePair<string, string> pair in snapshot)
                {
                    bindings[pair.Key] = pair.Value;
                }
            }

            return false;
        }
    }

    private static bool Match(JsonElement expected, JsonElement actual, Dictionary<string, string> bindings, string path, out string failure)
    {
        failure = string.Empty;
        if (expected.ValueKind == JsonValueKind.String)
        {
            string text = expected.GetString()!;
            if (text == Present)
            {
                return Check(actual.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null), path, "a value", actual, out failure);
            }

            if (text == Absent)
            {
                return Check(actual.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null, path, "no value", actual, out failure);
            }

            if (text.StartsWith("{{ref:", StringComparison.Ordinal) && text.EndsWith("}}", StringComparison.Ordinal))
            {
                string name = text[6..^2];
                if (!bindings.TryGetValue(name, out string? bound))
                {
                    failure = $"{path}: {text} is not bound";
                    return false;
                }

                return Check(actual.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) && Scalar(actual) == bound, path, bound, actual, out failure);
            }

            if (text.StartsWith("{{bind:", StringComparison.Ordinal) && text.EndsWith("}}", StringComparison.Ordinal))
            {
                string name = text[7..^2];
                if (actual.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                {
                    failure = $"{path}: expected a value to bind to {name}";
                    return false;
                }

                string value = Scalar(actual);
                if (bindings.TryGetValue(name, out string? bound))
                {
                    return Check(bound == value, path, bound, actual, out failure);
                }

                bindings[name] = value;
                return true;
            }
        }

        switch (expected.ValueKind)
        {
            case JsonValueKind.Object:
                if (actual.ValueKind != JsonValueKind.Object)
                {
                    failure = $"{path}: expected an object but found {actual.ValueKind}";
                    return false;
                }

                if (expected.TryGetProperty(Exact, out _))
                {
                    // "{{exact}}": the actual object carries no key the expectation does not write. A key whose
                    // value is null counts as absent, as it does for "{{absent}}".
                    foreach (JsonProperty extra in actual.EnumerateObject())
                    {
                        if (extra.Value.ValueKind != JsonValueKind.Null && !expected.TryGetProperty(extra.Name, out _))
                        {
                            failure = $"{path}: unexpected key \"{extra.Name}\" ({Exact})";
                            return false;
                        }
                    }
                }

                foreach (JsonProperty property in expected.EnumerateObject())
                {
                    if (property.Name == Exact)
                    {
                        continue;
                    }

                    JsonElement value = actual.TryGetProperty(property.Name, out JsonElement found) ? found : default;
                    if (!Match(property.Value, value, bindings, $"{path}.{property.Name}", out failure))
                    {
                        return false;
                    }
                }

                return true;

            case JsonValueKind.Array:
                if (actual.ValueKind != JsonValueKind.Array)
                {
                    failure = $"{path}: expected an array but found {actual.ValueKind}";
                    return false;
                }

                List<JsonElement> items = [.. expected.EnumerateArray()];
                List<JsonElement> got = [.. actual.EnumerateArray()];
                if (items.Count > 0 && items[0].ValueKind == JsonValueKind.String && items[0].ValueEquals(Unordered))
                {
                    return TryMatchUnordered(items[1..], got, bindings, out failure) || Prefix(path, ref failure);
                }

                if (items.Count != got.Count)
                {
                    failure = $"{path}: expected {items.Count} items but found {got.Count}";
                    return false;
                }

                for (int i = 0; i < items.Count; i++)
                {
                    if (!Match(items[i], got[i], bindings, $"{path}[{i}]", out failure))
                    {
                        return false;
                    }
                }

                return true;

            default:
                if (actual.ValueKind is JsonValueKind.Undefined)
                {
                    failure = $"{path}: missing, expected {expected.GetRawText()}";
                    return false;
                }

                bool kindsAgree = expected.ValueKind == actual.ValueKind
                    || ((expected.ValueKind is JsonValueKind.String or JsonValueKind.Number) && (actual.ValueKind is JsonValueKind.String or JsonValueKind.Number));
                return Check(kindsAgree && Scalar(expected) == Scalar(actual), path, expected.GetRawText(), actual, out failure);
        }
    }

    private static bool Prefix(string path, ref string failure)
    {
        failure = $"{path}: {failure}";
        return false;
    }

    private static string Scalar(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();

    private static bool Check(bool condition, string path, string expected, JsonElement actual, out string failure)
    {
        failure = condition ? string.Empty : $"{path}: expected {expected} but found {(actual.ValueKind == JsonValueKind.Undefined ? "nothing" : actual.GetRawText())}";
        return condition;
    }

    private static JsonNode? ResolveNode(JsonElement value, FlowWorld world, IReadOnlyDictionary<string, string> bindings) =>
        value.ValueKind switch
        {
            JsonValueKind.Object => new JsonObject(value.EnumerateObject().Select(p =>
                KeyValuePair.Create(ResolveString(p.Name, world, bindings), ResolveNode(p.Value, world, bindings)))),
            JsonValueKind.Array => new JsonArray([.. value.EnumerateArray().Select(v => ResolveNode(v, world, bindings))]),
            JsonValueKind.String => JsonValue.Create(ResolveString(value.GetString()!, world, bindings)),
            JsonValueKind.Null => null,
            _ => JsonNode.Parse(value.GetRawText()),
        };
}
