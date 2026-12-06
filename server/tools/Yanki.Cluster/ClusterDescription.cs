using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yanki.Cluster;

/// <summary>
/// The description of a running local cluster (<c>cluster.json</c> in the cluster's folder, format
/// <c>yanki-cluster/1</c>): what the other commands and the client probe read. It holds no secret: session tokens and
/// PFX passwords derive from the run secret in the environment (<see cref="SecretRules"/>), the connection string is
/// either the default LocalDB one or comes from <c>YANKILOAD_CONNECTION</c>. It does hold local paths, so it is a
/// working file, never a report.
/// </summary>
internal sealed record ClusterDescription
{
    public const string FormatName = "yanki-cluster/1";

    public string Format { get; init; } = FormatName;

    public required string Name { get; init; }

    public required string Root { get; init; }

    public DateTime CreatedUtc { get; init; }

    public DateTime UpdatedUtc { get; set; }

    public required DatabaseInfo Database { get; init; }

    public required SecretRules Secrets { get; init; }

    public required UsersInfo Users { get; init; }

    public required AffinityInfo Affinity { get; init; }

    public required List<NodeInfo> Nodes { get; init; }

    /// <summary>
    /// Search-role processes (M3, <c>search up</c>): each its own index directory in the cluster folder, mesh off; the
    /// load run's "search role and its indexer running" (docs/m3-plan.md §1.3 item 3). Not in <see cref="Nodes"/>.
    /// </summary>
    public List<NodeInfo> SearchNodes { get; init; } = [];

    /// <summary>
    /// The search processes take queries (m3-measure's search step): every node, api and search, starts with the mesh on
    /// and every node's and search process's certificate in the allow-list, so the api node reaches the search processes
    /// (<c>search up --mesh on</c>). Off: the item-3 load's "indexer running" layout, no query reaches them.
    /// </summary>
    public bool SearchMesh { get; set; }

    /// <summary>Extra <c>--set key=value</c> settings every node starts with (after the driver's own).</summary>
    public List<string> NodeSettings { get; init; } = [];

    public string PathOf(string file) => System.IO.Path.Combine(Root, file);

    public static string FileIn(string root) => System.IO.Path.Combine(root, "cluster.json");

    public static ClusterDescription? TryRead(string root)
    {
        string path = FileIn(root);
        if (!File.Exists(path))
        {
            return null;
        }

        using FileStream stream = File.OpenRead(path);
        return JsonSerializer.Deserialize(stream, ClusterJson.Default.ClusterDescription);
    }

    public void Write()
    {
        UpdatedUtc = DateTime.UtcNow;
        string path = FileIn(Root);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, ClusterJson.Default.ClusterDescription));
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary>The cluster's database. The connection string itself is never stored.</summary>
internal sealed record DatabaseInfo
{
    /// <summary>Initial catalog.</summary>
    public required string Name { get; init; }

    /// <summary>The LocalDB instance of the default connection string; null when <c>YANKILOAD_CONNECTION</c> named the instance.</summary>
    public string? LocalDbInstance { get; init; }

    /// <summary><c>up</c> created the LocalDB instance; <c>down</c> deletes it.</summary>
    public bool CreatedInstance { get; init; }

    /// <summary><c>up</c> created the database; <c>down</c> drops it. A database that existed is never dropped.</summary>
    public bool CreatedDatabase { get; init; }

    /// <summary>Folder of the database files when <c>up</c> created them (LocalDB).</summary>
    public string? FilesDirectory { get; init; }

    /// <summary>Data source (server and instance) the cluster was brought up on; <c>down</c> drops nothing elsewhere.</summary>
    public string? DataSource { get; init; }

    /// <summary>
    /// Value of the database's <c>yanki_cluster</c> extended property when <c>up</c> created it; <c>down</c> drops only a
    /// database that still carries it, and <c>up</c> refuses a database that carries any.
    /// </summary>
    public string? OwnerTag { get; init; }

    /// <summary>The environment variable the connection string came from, or null for the default LocalDB one.</summary>
    public string? ConnectionVariable { get; init; }
}

/// <summary>How a client derives what it needs from the run secret (environment variable <see cref="Variable"/>).</summary>
internal sealed record SecretRules
{
    public string Variable { get; init; } = Yanki.Tools.Shared.LoadSessionTokens.SecretVariable;

    /// <summary>Session token of seeded user <c>k</c> (Bearer and <c>Hello.token</c>).</summary>
    public string SessionToken { get; init; } = "base64url(HMAC-SHA256(secret, \"yanki-load-session/v1/\" + k)), no padding";

    /// <summary>Password of node <c>id</c>'s throw-away mesh PFX.</summary>
    public string PfxPassword { get; init; } = "base64url(HMAC-SHA256(secret, \"yanki-cluster-pfx/v1/\" + nodeId)), no padding";
}

/// <summary>The seeded users.</summary>
internal sealed record UsersInfo
{
    /// <summary>Seeded users: ordinals 0 .. Count-1.</summary>
    public int Count { get; init; }

    /// <summary>Login name of user <c>k</c> (<c>{0:D6}</c> is <c>k</c>); the id comes from <c>Welcome.userId</c>.</summary>
    public string NamePattern { get; init; } = "load-{0:D6}";

    /// <summary>Titles of the seeded large channels (the fan-out targets), e.g. <c>load-1k-0</c>.</summary>
    public List<string> LargeChannels { get; init; } = [];

    /// <summary>The <c>yanki-seed run</c> plan options the database was seeded with.</summary>
    public List<string> SeedOptions { get; init; } = [];
}

/// <summary>Processor masks (hex, logical processors), aligned to physical cores (plan §6).</summary>
internal sealed record AffinityInfo
{
    public string? Generator { get; init; }

    /// <summary>Applied to the SQL process only when it is the LocalDB instance this cluster created.</summary>
    public string? Sql { get; init; }

    /// <summary>The physical-core layout the masks were cut from, e.g. <c>16 cores / 32 logical</c>.</summary>
    public string? Topology { get; init; }
}

/// <summary>One node.</summary>
internal sealed record NodeInfo
{
    public int Index { get; init; }

    public required string NodeId { get; init; }

    /// <summary><c>running</c>, <c>killed</c>, <c>stopped</c> or <c>exited</c>.</summary>
    public string State { get; set; } = "stopped";

    /// <summary>Process id while running (0 otherwise).</summary>
    public int Pid { get; set; }

    public DateTime? StartedUtc { get; set; }

    /// <summary>Starts of this node so far (each start writes its own dump).</summary>
    public int Starts { get; set; }

    public required string HttpUrl { get; init; }

    public required string WsUrl { get; init; }

    public int MeshPort { get; init; }

    /// <summary>SHA-1 thumbprint of the node's mesh certificate (pinned by every node).</summary>
    public required string Thumbprint { get; init; }

    public required string PfxPath { get; init; }

    public required string DataDirectory { get; init; }

    public required string LogDirectory { get; init; }

    /// <summary>Instrument dump of the current (or last) start; written when the node stops gracefully.</summary>
    public string? DumpPath { get; set; }

    /// <summary>Processor mask (hex).</summary>
    public string? Affinity { get; init; }

    /// <summary>The mesh is on for this start (off for the one-node load run).</summary>
    public bool Mesh { get; set; } = true;

    /// <summary>The program of the current (or last) start: <c>yanki</c>, or <c>yanki-testnode</c> for M4's file load run.</summary>
    public string ProgramName { get; set; } = "yanki";

    /// <summary>The node's role (<c>api</c>; <c>search</c> for <see cref="ClusterDescription.SearchNodes"/>).</summary>
    public string Role { get; init; } = "api";

    /// <summary>A search node's index directory (<c>Yanki:Search:IndexDirectory</c>).</summary>
    public string? IndexDirectory { get; init; }
}

[JsonSerializable(typeof(ClusterDescription))]
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class ClusterJson : JsonSerializerContext;
