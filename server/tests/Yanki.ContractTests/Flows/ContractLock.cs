using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yanki.Core.Hosting;

namespace Yanki.ContractTests.Flows;

/// <summary>
/// The v1 freeze (T15; docs/m3-plan.md §1.3 item 1): <c>api/fixtures/v1.lock.json</c> names every frozen flow and every
/// frozen contract file (the client wire's proto, the OpenAPI document, the emoji set, the loss-audit vectors) with the
/// SHA-256 of its content, and names every fixture that is not frozen with the reason. The check fails when a frozen
/// file changed or disappeared, when a fixture is neither frozen nor excluded (an unlisted chat flow above the build's
/// level excepted, <see cref="IsOutsideAboveBuildLevel"/>), and when the lock lists something twice.
/// Changing a frozen file is a separate, explicit commit that also rewrites the digests: run the check with
/// <see cref="UpdateVariable"/>=1 (it rewrites the digests of the entries already listed and nothing else; it never adds,
/// removes or moves an entry). Freezing a flow is a second explicit act: with <see cref="FreezeVariable"/>=1 as well, the
/// update also lists the unlisted flows of the build's own level (<see cref="IsFreezableFlow"/>) and names each one.
/// </summary>
internal static class ContractLock
{
    /// <summary>Set to <c>1</c> to rewrite the digests of the listed entries on purpose.</summary>
    public const string UpdateVariable = "YANKI_UPDATE_CONTRACT_LOCK";

    /// <summary>
    /// Set to <c>1</c> together with <see cref="UpdateVariable"/> to freeze the unlisted flows of the build's own level
    /// (docs/protocol.md "M4 ekleri", Kilit); alone it does nothing.
    /// </summary>
    public const string FreezeVariable = "YANKI_FREEZE_CONTRACT_FLOWS";

    /// <summary>The lock's path below the repository root.</summary>
    public const string LockPath = "api/fixtures/v1.lock.json";

    /// <summary>
    /// SHA-256 of a file's text with CRLF read as LF (the repository stores text with LF; a checkout that converts
    /// line ends must not look like a change), lowercase hex.
    /// </summary>
    public static string Digest(string path)
    {
        string text = File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n", StringComparison.Ordinal);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>Every fixture file below <c>api/fixtures</c>, repository-relative with <c>/</c>, sorted.</summary>
    public static IReadOnlyList<string> Fixtures(string repositoryRoot)
    {
        var fixtures = new List<string>();
        foreach (string folder in new[] { "ws", "chat", "audit" })
        {
            string directory = Path.Combine(repositoryRoot, "api", "fixtures", folder);
            fixtures.AddRange(Directory.EnumerateFiles(directory, "*.json").Select(f => $"api/fixtures/{folder}/{Path.GetFileName(f)}"));
        }

        fixtures.Sort(StringComparer.Ordinal);
        return fixtures;
    }

    /// <summary>What is wrong with the lock in <paramref name="repositoryRoot"/>; empty when it holds.</summary>
    public static IReadOnlyList<string> Check(string repositoryRoot)
    {
        ArgumentNullException.ThrowIfNull(repositoryRoot);
        var problems = new List<string>();
        Lock contract = Read(repositoryRoot);

        foreach ((string path, string digest) in contract.Frozen)
        {
            string full = Path.Combine(repositoryRoot, path);
            if (!File.Exists(full))
            {
                problems.Add($"{path}: frozen but missing (a frozen flow or file is never removed in v1)");
            }
            else if (!string.Equals(Digest(full), digest, StringComparison.Ordinal))
            {
                problems.Add($"{path}: frozen but changed (a change to a frozen file is its own commit that also runs {UpdateVariable}=1)");
            }
        }

        foreach (string fixture in Fixtures(repositoryRoot))
        {
            bool frozen = contract.Frozen.ContainsKey(fixture);
            bool excluded = contract.Excluded.ContainsKey(fixture);
            if (!frozen && !excluded && IsOutsideAboveBuildLevel(repositoryRoot, fixture))
            {
                continue;
            }

            if (!frozen && !excluded)
            {
                problems.Add(IsFreezableFlow(repositoryRoot, fixture)
                    ? $"{fixture}: neither frozen nor excluded in {LockPath} (the lead freezes it with {UpdateVariable}=1 and {FreezeVariable}=1, or excludes it by hand with a reason)"
                    : $"{fixture}: neither frozen nor excluded in {LockPath} (the lead lists it by hand: frozen, or excluded with a reason)");
            }
            else if (frozen && excluded)
            {
                problems.Add($"{fixture}: both frozen and excluded in {LockPath}");
            }
        }

        foreach (string path in contract.Excluded.Keys.Where(p => !File.Exists(Path.Combine(repositoryRoot, p))))
        {
            problems.Add($"{path}: excluded but missing (remove the entry)");
        }

        problems.AddRange(contract.Duplicates.Select(d => $"{d}: listed twice in {LockPath}"));
        return problems;
    }

    /// <summary>
    /// Whether <paramref name="fixture"/> is a chat flow of the build's own level (<see cref="NodeFeatureLevel.Current"/>)
    /// and not an internal one: what an update with <see cref="FreezeVariable"/> may freeze when the lock does not list it
    /// (docs/protocol.md "M4 ekleri", Kilit). Until m4-level4 the check counted an unlisted level-4 flow as "outside, M4";
    /// the raise ended that, and every unlisted fixture is now a problem.
    /// </summary>
    public static bool IsFreezableFlow(string repositoryRoot, string fixture)
    {
        ArgumentNullException.ThrowIfNull(repositoryRoot);
        ArgumentNullException.ThrowIfNull(fixture);
        return !Path.GetFileName(fixture).StartsWith("internal_", StringComparison.Ordinal)
            && ChatFlowLevel(repositoryRoot, fixture) == NodeFeatureLevel.Current;
    }

    /// <summary>
    /// Whether <paramref name="fixture"/> is a chat flow whose own <c>featureLevel</c> is above the build's level
    /// (<see cref="NodeFeatureLevel.Current"/>): "outside, M&lt;level&gt;" until the build announces that level, so the
    /// check counts it as neither a problem nor freezable (docs/protocol.md "M5 ekleri", Kilit). A flow of a coming level
    /// arrives with the package that passes it and no package edits the lock for it; when the level's package raises the
    /// constant, these flows become the build's own and the lead freezes or excludes them (M4 ended its own "outside, M4"
    /// rule at m4-level4; the rule is general since m5-contracts, so m5-level5's raise was a change of constants only, and
    /// no flow is outside today).
    /// </summary>
    public static bool IsOutsideAboveBuildLevel(string repositoryRoot, string fixture)
    {
        ArgumentNullException.ThrowIfNull(repositoryRoot);
        ArgumentNullException.ThrowIfNull(fixture);
        return ChatFlowLevel(repositoryRoot, fixture) is { } level && level > NodeFeatureLevel.Current;
    }

    /// <summary>The <c>featureLevel</c> a chat flow names, or null for another fixture, a flow without one or a file that does not parse.</summary>
    private static int? ChatFlowLevel(string repositoryRoot, string fixture)
    {
        if (!fixture.StartsWith("api/fixtures/chat/", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(repositoryRoot, fixture)));
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("featureLevel", out JsonElement level)
                && level.ValueKind == JsonValueKind.Number
                && level.TryGetInt32(out int value)
                    ? value
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Rewrites the digests of the frozen entries that exist. With <paramref name="freezeFlows"/> (the lead's explicit
    /// <see cref="FreezeVariable"/>) it also lists in <c>flows</c> every flow that is neither frozen nor excluded and is of
    /// the build's own level (<see cref="IsFreezableFlow"/>). No entry is removed or moved, and every other fixture stays as
    /// the lead wrote the lists. Returns the flows it listed, sorted (empty without <paramref name="freezeFlows"/>).
    /// </summary>
    public static IReadOnlyList<string> UpdateDigests(string repositoryRoot, bool freezeFlows = false)
    {
        ArgumentNullException.ThrowIfNull(repositoryRoot);
        string lockFile = Path.Combine(repositoryRoot, LockPath);
        JsonNode root = JsonNode.Parse(File.ReadAllText(lockFile, Encoding.UTF8))!;
        Lock contract = Read(repositoryRoot);
        List<string> freeze = freezeFlows
            ? [.. Fixtures(repositoryRoot).Where(f =>
                !contract.Frozen.ContainsKey(f) && !contract.Excluded.ContainsKey(f) && IsFreezableFlow(repositoryRoot, f))]
            : [];
        if (freeze.Count > 0)
        {
            // Placed in order among the frozen flows (the lists are kept sorted by path).
            JsonObject flows = root["flows"]!.AsObject();
            List<KeyValuePair<string, JsonNode?>> entries = [.. flows];
            flows.Clear();
            foreach (KeyValuePair<string, JsonNode?> entry in entries
                .Concat(freeze.Select(f => new KeyValuePair<string, JsonNode?>(f, JsonValue.Create(string.Empty))))
                .OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                flows.Add(entry.Key, entry.Value);
            }
        }

        foreach (string section in new[] { "flows", "files" })
        {
            JsonObject entries = root[section]!.AsObject();
            foreach (string path in entries.Select(e => e.Key).ToList())
            {
                string full = Path.Combine(repositoryRoot, path);
                if (File.Exists(full))
                {
                    entries[path] = Digest(full);
                }
            }
        }

        File.WriteAllText(lockFile, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n", new UTF8Encoding(false));
        return freeze;
    }

    /// <summary>The frozen flows with their names (no folder, no extension): what the runners must run.</summary>
    public static IReadOnlyList<string> FrozenFlowNames(string repositoryRoot) =>
        [.. Read(repositoryRoot).Frozen.Keys
            .Where(p => p.StartsWith("api/fixtures/ws/", StringComparison.Ordinal) || p.StartsWith("api/fixtures/chat/", StringComparison.Ordinal))
            .Select(Path.GetFileNameWithoutExtension)
            .OfType<string>()];

    private static Lock Read(string repositoryRoot)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(repositoryRoot, LockPath)));
        JsonElement root = document.RootElement;
        var frozen = new Dictionary<string, string>(StringComparer.Ordinal);
        var excluded = new Dictionary<string, string>(StringComparer.Ordinal);
        var duplicates = new List<string>();
        foreach (string section in new[] { "flows", "files" })
        {
            foreach (JsonProperty entry in root.GetProperty(section).EnumerateObject())
            {
                if (!frozen.TryAdd(entry.Name, entry.Value.GetString() ?? string.Empty))
                {
                    duplicates.Add(entry.Name);
                }
            }
        }

        foreach (JsonProperty entry in root.GetProperty("excluded").EnumerateObject())
        {
            if (!excluded.TryAdd(entry.Name, entry.Value.GetString() ?? string.Empty))
            {
                duplicates.Add(entry.Name);
            }
        }

        return new Lock(frozen, excluded, duplicates);
    }

    private sealed record Lock(Dictionary<string, string> Frozen, Dictionary<string, string> Excluded, List<string> Duplicates);
}
