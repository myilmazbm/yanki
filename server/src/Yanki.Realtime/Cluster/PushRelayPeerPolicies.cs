using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// The two certificate policies of the push relay's connection (M5, T15 c), with the meaning of the mesh's
/// (<see cref="MeshPeerCertificatePolicy"/>: a thumbprint pins one certificate, a subject counts only with a chain that
/// validates without error; validity and extended key usage are never waived), but with lists of their own, so neither
/// side's identity is accepted anywhere else:
/// <list type="bullet">
/// <item><see cref="InnerNodes"/>: the relay judges a dialling inner node (purpose client) against
/// <c>Yanki:Push:Relay:AllowedClientThumbprints</c> and <c>AllowedClientSubjects</c>;</item>
/// <item><see cref="Relay"/>: an inner node judges the relay it dialled (purpose server) against
/// <c>Yanki:Push:Relay:AllowedThumbprints</c> and <c>AllowedSubjects</c>; the mesh's policy refuses the same identity
/// (<see cref="RelayIdentity"/>).</item>
/// </list>
/// </summary>
public sealed class PushRelayPeerPolicies
{
    /// <summary>Creates both policies from the push settings.</summary>
    public PushRelayPeerPolicies(IOptions<PushOptions> options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        PushRelayOptions relay = options.Value.Relay ?? new PushRelayOptions();
        InnerNodes = new MeshPeerCertificatePolicy(
            new ClusterOptions
            {
                AllowedPeerThumbprints = relay.AllowedClientThumbprints ?? [],
                AllowedPeerSubjects = relay.AllowedClientSubjects ?? [],
            },
            timeProvider);
        Relay = new MeshPeerCertificatePolicy(
            new ClusterOptions
            {
                AllowedPeerThumbprints = relay.AllowedThumbprints ?? [],
                AllowedPeerSubjects = relay.AllowedSubjects ?? [],
            },
            timeProvider);
    }

    /// <summary>The relay's judgement of the inner nodes that dial it (purpose <see cref="MeshCertificatePurpose.Client"/>).</summary>
    public MeshPeerCertificatePolicy InnerNodes { get; }

    /// <summary>An inner node's judgement of the relay it dials (purpose <see cref="MeshCertificatePurpose.Server"/>).</summary>
    public MeshPeerCertificatePolicy Relay { get; }

    /// <summary>The relay's identity as this node's configuration names it: the identities the mesh never accepts.</summary>
    /// <param name="options">The push settings.</param>
    public static PeerIdentityList RelayIdentity(PushOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        PushRelayOptions relay = options.Relay ?? new PushRelayOptions();
        return new PeerIdentityList(relay.AllowedThumbprints ?? [], relay.AllowedSubjects ?? []);
    }
}
