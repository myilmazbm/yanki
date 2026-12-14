using Yanki.Core.Configuration;
using Yanki.Core.Hosting;

namespace Yanki.Server.Hosting;

/// <summary>
/// What this process opens, decided once from configuration while the builder is created: the roles
/// and whether the node runs the mesh listener. Kestrel's bindings are fixed before the container
/// exists, so the decision cannot wait for the options; the same instance is registered as a singleton
/// and read by <see cref="Modules.MapModules"/>, so the listener and the mapped endpoints never disagree.
/// </summary>
/// <remarks>
/// <para>Endpoints by role: <c>/healthz</c>, <c>/readyz</c> and <c>/api/v1/ping</c> on every node;
/// <c>/ws</c>, the identity endpoints (<c>/api/v1/auth</c>, <c>/api/v1/admin</c>) and the chat API on
/// <see cref="NodeRole.Api"/>; the mesh listener on its own port, on an <see cref="NodeRole.Api"/> or
/// <see cref="NodeRole.Search"/> node with <c>Yanki:Cluster:Enabled</c>. Only api nodes join the broadcast stream
/// (plan T9); a search-only node serves the M3 search service there and refuses every
/// <c>MeshService.Stream</c> (its mesh is never started; docs/protocol.md "Mesh (M3)", T10).</para>
/// <para>Values that do not parse count as "no role" and "mesh off" here; the options validation
/// rejects them at start with the real message.</para>
/// </remarks>
/// <param name="Roles">Roles from <c>Yanki:Node:Roles</c> (after <c>--role</c>).</param>
/// <param name="MeshListener">True when the mesh listener is bound on <see cref="MeshPort"/>.</param>
/// <param name="MeshPort">The mesh port (<c>Yanki:Cluster:MeshPort</c>); meaningful only with <see cref="MeshListener"/>.</param>
internal sealed record HostingPlan(NodeRole Roles, bool MeshListener, int MeshPort)
{
    /// <summary>True when the node serves clients: <c>/ws</c>, sign-in, admin and chat endpoints.</summary>
    public bool ServesClients => (Roles & NodeRole.Api) == NodeRole.Api;

    /// <summary>
    /// True when the node joins the broadcast mesh (an api node with the mesh listener): it publishes chat events, runs
    /// the catch-up and is bound by the margin, skew and pool rules made for it. A search-only node runs the listener
    /// (<see cref="MeshListener"/>) but none of this.
    /// </summary>
    public bool JoinsBroadcast => MeshListener && ServesClients;

    /// <summary>True when the node answers search requests (M3, T10): over the mesh listener, and in process on an api node.</summary>
    public bool ServesSearch => (Roles & NodeRole.Search) == NodeRole.Search;

    /// <summary>
    /// True when <c>push-relay</c> is the node's only role (M5, T15 c): the SQL-less node of the DMZ. It registers the
    /// relay and the host's own services only (<see cref="PushRelayHosting"/>): no data layer, no cluster membership, no
    /// key ring, no client endpoints.
    /// </summary>
    public bool RelayOnly => Roles == NodeRole.PushRelay;

    /// <summary>
    /// True when the node opens the relay's listener on <see cref="RelayPort"/> (M5): a relay-only node always; a node
    /// that combines <c>push-relay</c> with other roles (<c>all</c>) only when <c>Yanki:Push:Relay:AllowedClientThumbprints</c>
    /// or <c>AllowedClientSubjects</c> names an inner node, so an installation that never configured a relay opens no port.
    /// </summary>
    public bool RelayListener { get; init; }

    /// <summary>The relay's port (<c>Yanki:Push:Relay:Port</c>); meaningful only with <see cref="RelayListener"/>.</summary>
    public int RelayPort { get; init; } = 9445;

    /// <summary>True when Kestrel's endpoints are bound in code (<see cref="MeshListener.Bind"/>) rather than by <c>UseUrls</c>.</summary>
    public bool BindsInCode => MeshListener || RelayListener;

    /// <summary>Derives the plan from the assembled configuration.</summary>
    /// <param name="configuration">Configuration after every source, the command line included.</param>
    /// <returns>The plan.</returns>
    public static HostingPlan From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var rolesValue = configuration[$"{YankiConfiguration.NodeSection}:Roles"];
        if (string.IsNullOrWhiteSpace(rolesValue))
        {
            rolesValue = new NodeOptions().Roles;
        }

        var roles = NodeRoles.TryParse(rolesValue, out var parsed, out _) ? parsed : NodeRole.None;

        var enabled = bool.TryParse(configuration[$"{ClusterOptions.SectionName}:{nameof(ClusterOptions.Enabled)}"], out var on) && on;
        var port = int.TryParse(
            configuration[$"{ClusterOptions.SectionName}:{nameof(ClusterOptions.MeshPort)}"],
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out var configuredPort)
            ? configuredPort
            : ClusterOptions.DefaultMeshPort;

        var meshListener = enabled && (roles & (NodeRole.Api | NodeRole.Search)) != NodeRole.None && port is >= 1 and <= 65_535;

        // M5 (m5-push-relay): the relay's listener.
        var relayPort = int.TryParse(
            configuration[$"{PushOptions.SectionName}:Relay:{nameof(PushRelayOptions.Port)}"],
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out var configuredRelayPort)
            ? configuredRelayPort
            : new PushRelayOptions().Port;
        var relayRole = (roles & NodeRole.PushRelay) == NodeRole.PushRelay;
        var clientsListed = Listed(configuration, nameof(PushRelayOptions.AllowedClientThumbprints)) ||
            Listed(configuration, nameof(PushRelayOptions.AllowedClientSubjects));
        var relayListener = relayRole && (roles == NodeRole.PushRelay || clientsListed) && relayPort is >= 1 and <= 65_535;

        return new HostingPlan(roles, meshListener, port) { RelayListener = relayListener, RelayPort = relayPort };
    }

    private static bool Listed(IConfiguration configuration, string key) =>
        configuration.GetSection($"{PushOptions.SectionName}:Relay:{key}")
            .GetChildren()
            .Any(static entry => !string.IsNullOrWhiteSpace(entry.Value));
}
