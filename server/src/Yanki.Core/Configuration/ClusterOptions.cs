using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace Yanki.Core.Configuration;

/// <summary>
/// <c>Yanki:Cluster</c> — the node-to-node gRPC mesh (docs/protocol.md "Mesh (M2)", plan T9, T3 i) and
/// the <c>cluster_nodes</c> heartbeat. Used by m2-mesh (links, catch-up triggers, presence), m2-hub-delivery
/// (catch-up window) and m2-hosting (the mesh Kestrel endpoint, its certificate and <c>doctor</c>).
/// </summary>
/// <remarks>
/// <para>Frozen by m2-contracts-seams. <see cref="ValidateClusterOptions"/> checks what the options can
/// say about themselves; whether the certificate resolves, the port is free and peers are reachable is
/// checked by m2-hosting (startup and <c>doctor</c>).</para>
/// <para>Only nodes with the <c>api</c> role join the mesh in M2. A node with <see cref="Enabled"/> false
/// (the default, a single-node deployment) runs no mesh listener and dials nobody; events then reach
/// only local connections, which is complete on one node.</para>
/// </remarks>
public sealed class ClusterOptions
{
    /// <summary>Configuration section these options are bound from.</summary>
    public const string SectionName = YankiConfiguration.ClusterSection;

    /// <summary>Default mesh port (plan K4).</summary>
    public const int DefaultMeshPort = 9443;

    /// <summary>Joins the mesh. Every node of a multi-node deployment sets it; the mesh never runs without TLS.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Deployment identifier carried in <c>NodeHello.cluster_id</c>; a mismatch closes the link. Prevents
    /// two clusters from joining by mistake. Not an authentication factor.
    /// </summary>
    [Required(AllowEmptyStrings = false)]
    [RegularExpression("^[A-Za-z0-9._-]{1,64}$", ErrorMessage = "Yanki:Cluster:ClusterId must be 1-64 characters of letters, digits, '.', '_' or '-'.")]
    public string ClusterId { get; set; } = "yanki";

    /// <summary>
    /// Port of the mesh listener, a Kestrel endpoint separate from the client port; gRPC is served on
    /// this endpoint only (m2-hosting). Published to peers through <c>cluster_nodes.grpc_port</c>.
    /// </summary>
    [Range(1, 65_535)]
    public int MeshPort { get; set; } = DefaultMeshPort;

    /// <summary>
    /// The one address the mesh listener binds, an IP address literal of this machine (<c>10.0.0.5</c>, <c>::1</c>).
    /// Absent (the default), the listener binds every address, which nodes on separate machines need. Given, the
    /// listener binds that address only, and the node publishes it in <c>cluster_nodes.host_name</c> as the host its
    /// peers dial instead of the machine name (see <see cref="DialHost"/>). A cluster whose nodes all run on one
    /// machine sets <c>127.0.0.1</c>: the mesh then never listens beyond loopback.
    /// </summary>
    public string? MeshListenAddress { get; set; }

    /// <summary>
    /// The certificate this node presents on the mesh, as server and as client. K4 (mutual TLS): it must
    /// be valid for client authentication too (a dedicated template or the auto-enrolled "Computer"
    /// template; the "Web Server" template is not widened).
    /// </summary>
    public CertificateOptions Certificate { get; set; } = new();

    /// <summary>
    /// SHA-1 thumbprints of peer certificates this node accepts (K4). From local configuration only,
    /// never from SQL. Every peer certificate must be within its validity period and carry an extended key
    /// usage naming the side it is presented on; a pin never waives that. A pinned thumbprint excuses only an
    /// untrusted root, a partial chain and an unknown or offline revocation status: a revoked certificate or
    /// any other chain error is refused even when pinned (docs/configuration.md "Karşılıklı TLS (K4)").
    /// </summary>
    public string[] AllowedPeerThumbprints { get; set; } = [];

    /// <summary>
    /// Exact subject names (<c>CN=node1.corp.example</c>) of accepted peer certificates (K4). A subject match
    /// counts only with a chain that validates without any error (trusted root, revocation known and good).
    /// </summary>
    public string[] AllowedPeerSubjects { get; set; } = [];

    /// <summary>
    /// Interval of the mesh <c>Heartbeat</c>: the catch-up watermark of a quiet link (see
    /// <see cref="CatchUpMarginMs"/>), which also doubles as the clock-skew probe.
    /// </summary>
    [Range(250, 60_000)]
    public int HeartbeatIntervalMs { get; set; } = 2_000;

    /// <summary>A link that receives nothing (not even a heartbeat) for this long is dropped as uncontrolled.</summary>
    [Range(1_000, 300_000)]
    public int LinkTimeoutMs { get; set; } = 6_000;

    /// <summary>Interval of this node's <c>cluster_nodes</c> heartbeat row update.</summary>
    [Range(1_000, 60_000)]
    public int NodeHeartbeatIntervalMs { get; set; } = 5_000;

    /// <summary>
    /// A node counts as alive while its <c>cluster_nodes</c> heartbeat, judged by the SQL Server clock, is
    /// newer than this. Also when a dead node's users become <c>OFFLINE</c> (docs/protocol.md "Presence").
    /// </summary>
    [Range(2_000, 600_000)]
    public int NodeAliveWindowMs { get; set; } = 15_000;

    /// <summary>
    /// Frames queued per peer. A full queue never blocks the publisher: ephemeral frames are dropped first,
    /// and when a durable frame does not fit the link is dropped and catch-up (T3 i) repairs it.
    /// </summary>
    [Range(64, 1_000_000)]
    public int PeerQueueCapacity { get; set; } = 16_384;

    /// <summary>
    /// The catch-up margin (docs/protocol.md "Mesh (M2)", T3 i). A link trigger (link lost, gap in
    /// <c>link_seq</c>, link restored) reads from the link's watermark minus this; the watermark is the later
    /// of the time inside the <c>event_id</c> of the last in-order <c>Publish</c> and the <c>ts</c> of the last
    /// in-order <c>Heartbeat</c> received on that link (for a restored link: the link that dropped). A
    /// <c>Heartbeat</c> is put into the same ordered peer queue as the <c>Publish</c> frames, with the sender's
    /// time at that moment, and never sent out of band, so every frame after it was enqueued at or after that
    /// time and a quiet peer does not make the window grow. With neither on the link since it was
    /// established, from this node's time of link establishment minus this plus <see cref="MaxClockSkewMs"/>.
    /// The first link with a peer incarnation reads from the later of
    /// the time inside <c>NodeHello.incarnation</c> minus this and this node's process start minus this plus
    /// <see cref="MaxClockSkewMs"/>. A periodic run (<see cref="UnreachableCatchUpIntervalMs"/>) reads from the
    /// previous run's upper bound minus this. Windows have no upper bound.
    /// </summary>
    /// <remarks>
    /// Requirement: larger than the longest time between making an id (a message id, an event id) and
    /// publishing its event on the writing node, that is the write transaction including lock and pool
    /// waits, so that an event whose id is older but which was published later is still covered. Periodic
    /// runs rest on this node's clock, so there it must exceed that time plus <see cref="MaxClockSkewMs"/>.
    /// The longest such time the code allows is the database command timeout plus the connection pool wait
    /// (<c>Connect Timeout</c>) plus the connect retries (<c>Connect Retry Count</c> × (<c>Connect Retry
    /// Interval</c> + <c>Connect Timeout</c>)); the server never retries a write that made an id with the same id.
    /// The default, 10 000 ms, rests on the host's defaults for these values: on a mesh node the host sets
    /// <c>Connect Timeout</c> 4 s and <c>Connect Retry Count</c> 0 when the connection string does not set them,
    /// which with the default 5 s command timeout gives 9 s, plus 0.5 s of allowed skew. A connection string or a
    /// command timeout that lengthens the window needs a larger margin: <see cref="ValidateClusterOptions"/> checks
    /// that the margin is larger than <see cref="MaxClockSkewMs"/>, and the host validates it against the database
    /// settings at startup (this assembly does not see <c>Yanki:Database</c>). When the measured skew exceeds <see cref="MaxClockSkewMs"/>, the margin used by
    /// the bounds that rest on this node's clock grows by the measured skew and the event is logged as an
    /// error; the bounds taken from an <c>event_id</c> or an incarnation do not depend on skew between nodes.
    /// They do assume that the writing node's id clock never goes back: every UUIDv7 a process makes comes
    /// from one monotonic source (<see cref="Ids.UuidV7"/>, time = max(last, now)), so a backward step of the
    /// wall clock cannot give a lost message an id older than the last in-order <c>Publish</c>.
    /// </remarks>
    [Range(100, 600_000)]
    public int CatchUpMarginMs { get; set; } = 10_000;

    /// <summary>
    /// Clock skew between nodes that is tolerated without enlarging the catch-up margin; added to the margin
    /// for the bounds that rest on this node's time of link establishment or process start.
    /// </summary>
    [Range(1, 60_000)]
    public int MaxClockSkewMs { get; set; } = 500;

    /// <summary>
    /// Period of the catch-up that runs while a peer is alive in <c>cluster_nodes</c> but its link is down.
    /// Each run reads from the previous run's upper bound (this node's time when that run started reading; the
    /// run itself reads to the end) minus <see cref="CatchUpMarginMs"/>.
    /// </summary>
    [Range(500, 600_000)]
    public int UnreachableCatchUpIntervalMs { get; set; } = 5_000;

    /// <summary>Timeout of one dial attempt, TLS handshake and both <c>NodeHello</c>s included.</summary>
    [Range(100, 60_000)]
    public int ConnectTimeoutMs { get; set; } = 5_000;

    /// <summary>Upper bound of the jittered back-off between dial attempts to an unreachable peer.</summary>
    [Range(100, 300_000)]
    public int ReconnectDelayMaxMs { get; set; } = 5_000;

    /// <summary>The catch-up margin.</summary>
    public TimeSpan CatchUpMargin => TimeSpan.FromMilliseconds(CatchUpMarginMs);

    /// <summary>How long a <c>cluster_nodes</c> row counts as alive.</summary>
    public TimeSpan NodeAliveWindow => TimeSpan.FromMilliseconds(NodeAliveWindowMs);

    /// <summary>
    /// The host this node's peers dial, published in <c>cluster_nodes.host_name</c>: <see cref="MeshListenAddress"/>
    /// when it is set, else <paramref name="machineName"/>.
    /// </summary>
    /// <param name="machineName">The machine name (<c>INodeInfo.HostName</c>).</param>
    public string DialHost(string machineName) =>
        string.IsNullOrWhiteSpace(MeshListenAddress) ? machineName : MeshListenAddress.Trim();

    /// <summary>
    /// Reads <see cref="MeshListenAddress"/>: null (every address) when absent, else the one address it names.
    /// </summary>
    /// <param name="value">The configured value.</param>
    /// <param name="address">The address, or null for every address.</param>
    /// <param name="error">Why the value is refused, worded for an operator; null when it is accepted.</param>
    /// <returns>True when the value is accepted.</returns>
    public static bool TryParseMeshListenAddress(string? value, out IPAddress? address, out string? error)
    {
        address = null;
        error = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        string text = value.Trim();
        const string Hint = "give one IP address of this machine (for example 10.0.0.5, or 127.0.0.1 for a cluster on one machine), " +
            "or leave it unset to listen on every address";

        // IPAddress.TryParse also reads "1" and "10.5" as IPv4 addresses; an operator who wrote those meant something
        // else. A dotted address must be the four-part form it reads back as; a host name never parses; the brackets of
        // a url's IPv6 host are not part of the address.
        if (text.StartsWith('[') ||
            !IPAddress.TryParse(text, out IPAddress? parsed) ||
            (parsed.AddressFamily == AddressFamily.InterNetwork && !string.Equals(parsed.ToString(), text, StringComparison.Ordinal)) ||
            (parsed.AddressFamily == AddressFamily.InterNetworkV6 && !text.Contains(':', StringComparison.Ordinal)))
        {
            error = $"Yanki:Cluster:MeshListenAddress '{text}' is not an IP address: {Hint}. Host names (also 'localhost') and brackets are not accepted.";
            return false;
        }

        if (parsed.Equals(IPAddress.Any) || parsed.Equals(IPAddress.IPv6Any))
        {
            error = $"Yanki:Cluster:MeshListenAddress '{text}' names no single address: {Hint}.";
            return false;
        }

        if (parsed.Equals(IPAddress.Broadcast) || parsed.IsIPv6Multicast ||
            (parsed.AddressFamily == AddressFamily.InterNetwork && (parsed.GetAddressBytes()[0] & 0xF0) == 0xE0))
        {
            error = $"Yanki:Cluster:MeshListenAddress '{text}' is a broadcast or multicast address: {Hint}.";
            return false;
        }

        // The node publishes the address as the host its peers dial: a zone index ('%3') is this machine's interface
        // number and means nothing on another machine, and a link-local address is reachable only on one link.
        if (parsed.AddressFamily == AddressFamily.InterNetworkV6 && (parsed.ScopeId != 0 || parsed.IsIPv6LinkLocal))
        {
            error = $"Yanki:Cluster:MeshListenAddress '{text}' is a link-local address, which other nodes cannot dial reliably: {Hint}.";
            return false;
        }

        address = parsed;
        return true;
    }
}

/// <summary>Intrinsic validation of <see cref="ClusterOptions"/>.</summary>
public sealed class ValidateClusterOptions : IValidateOptions<ClusterOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, ClusterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        DataAnnotationsValidation.Collect(options, failures);

        // The margin must also exceed the longest time from making an id to publishing its event (the write
        // transaction including lock and pool waits; docs/protocol.md "Mesh (M2)"). Those bounds live in
        // Yanki:Database, which this assembly does not see; the host checks them (M2 wave 1, hosting). Here
        // only the part visible in this section, the allowed skew of the periodic runs, is checked.
        if (options.CatchUpMarginMs <= options.MaxClockSkewMs)
        {
            failures.Add("Yanki:Cluster:CatchUpMarginMs must be larger than Yanki:Cluster:MaxClockSkewMs.");
        }

        if (options.LinkTimeoutMs <= options.HeartbeatIntervalMs)
        {
            failures.Add("Yanki:Cluster:LinkTimeoutMs must be larger than Yanki:Cluster:HeartbeatIntervalMs.");
        }

        if (options.NodeAliveWindowMs <= options.NodeHeartbeatIntervalMs)
        {
            failures.Add("Yanki:Cluster:NodeAliveWindowMs must be larger than Yanki:Cluster:NodeHeartbeatIntervalMs.");
        }

        if (options.Enabled)
        {
            // K4 (mutual TLS): a mesh node must know whom it accepts. The list comes
            // from local configuration only.
            if (options.AllowedPeerThumbprints.Length == 0 && options.AllowedPeerSubjects.Length == 0)
            {
                failures.Add("Yanki:Cluster:Enabled requires Yanki:Cluster:AllowedPeerThumbprints or Yanki:Cluster:AllowedPeerSubjects.");
            }

            if (options.Certificate.Source == CertificateSource.DevCert)
            {
                failures.Add("Yanki:Cluster:Enabled requires Yanki:Cluster:Certificate (Store or Pfx); the mesh never runs on the development certificate.");
            }
        }

        if (!ClusterOptions.TryParseMeshListenAddress(options.MeshListenAddress, out _, out string? addressError))
        {
            failures.Add(addressError!);
        }

        foreach (string thumbprint in options.AllowedPeerThumbprints)
        {
            string normalized = ValidateServerOptions.NormalizeThumbprint(thumbprint ?? string.Empty);
            if (normalized.Length != 40 || !normalized.All(Uri.IsHexDigit))
            {
                failures.Add("Yanki:Cluster:AllowedPeerThumbprints must hold 40-hex-digit SHA-1 thumbprints.");
                break;
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
