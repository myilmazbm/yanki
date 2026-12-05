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
/// file changed or disappeared, when a fixture is neither frozen nor excluded (an unlisted M4 flow excepted until the
/// build announces level 4, <see cref="IsOutsideM4"/>), and when the lock lists something twice.
/// Changing a frozen file is a separate, explicit commit that also rewrites the digests: run the check with
/// <see cref="UpdateVariable"/>=1 (it rewrites the digests of the entries already listed, never the lists).
/// </summary>
internal static class ContractLock
{
    /// <summary>Set to <c>1</c> to rewrite the digests of the listed entries on purpose.</summary>
    public const string UpdateVariable = "YANKI_UPDATE_CONTRACT_LOCK";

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
            if (!frozen && !excluded && IsOutsideM4(repositoryRoot, fixture))
            {
                continue;
            }

            if (!frozen && !excluded)
            {
                problems.Add($"{fixture}: neither frozen nor excluded in {LockPath} (the lead decides which)");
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
    /// Whether <paramref name="fixture"/> is an unlisted M4 flow, which the check counts as "outside, M4" without an entry
    /// (docs/protocol.md "M4 ekleri", Kilit): a chat flow whose own <c>featureLevel</c> is <see cref="NodeFeatureLevel.M4"/>
    /// while the build's level (<see cref="NodeFeatureLevel.Current"/>) is below it. When m4-level4 raises the build's
    /// level, the lead's lock commit lists these flows and the rule stops applying; every flow below level 4, and every
    /// fixture outside <c>api/fixtures/chat</c>, stays strict.
    /// </summary>
    public static bool IsOutsideM4(string repositoryRoot, string fixture)
    {
        if (NodeFeatureLevel.Current >= NodeFeatureLevel.M4 || !fixture.StartsWith("api/fixtures/chat/", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(repositoryRoot, fixture)));
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("featureLevel", out JsonElement level)
                && level.ValueKind == JsonValueKind.Number
                && level.TryGetInt32(out int value)
                && value == NodeFeatureLevel.M4;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Rewrites the digests of the frozen entries that exist; the lists stay as the lead wrote them.</summary>
    public static void UpdateDigests(string repositoryRoot)
    {
        ArgumentNullException.ThrowIfNull(repositoryRoot);
        string lockFile = Path.Combine(repositoryRoot, LockPath);
        JsonNode root = JsonNode.Parse(File.ReadAllText(lockFile, Encoding.UTF8))!;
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
