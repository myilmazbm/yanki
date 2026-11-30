namespace Yanki.Core.Hosting;

/// <summary>
/// The feature level this node announces (docs/m3-plan.md P1; docs/protocol.md "Duyuru ve sürüm uyumu (T8)"): to clients
/// in <c>Welcome.featureLevel</c> (m3-hub) and to peers in <c>NodeHello.feature_level</c> (m3-search-query, which also
/// refuses a peer below <see cref="M3"/> once this node announces it). Singleton; registered by <c>Modules.AddModules</c>
/// with <see cref="Current"/> through <c>TryAdd</c>. It is not an operator option: tests raise it with the integration
/// tests' one helper (<c>Yanki.IntegrationTests.Host.FeatureLevelTestHost</c>, which replaces the registration), and the
/// lead raises <see cref="Current"/> in one commit when wave 1 of M3 is merged.
/// </summary>
/// <remarks>
/// Open for the lead (seams review S5): P1 ties announcing a level to accepting its writes, but whether a node below
/// <see cref="M3"/> also refuses M3 requests (WebSocket <c>INVALID_FRAME</c> for an M3 body, M3 HTTP routes <c>404</c>)
/// or only the announcement is gated is not decided. A package that needs the answer asks; none gates acceptance on
/// <see cref="AnnouncesM3"/> in its own way meanwhile.
/// </remarks>
/// <param name="Level">The announced level; 0 announces nothing (an M2 node: the fields stay absent on the wire).</param>
public sealed record NodeFeatureLevel(int Level)
{
    /// <summary>
    /// The level every node of this build announces. M2's meaning (0: no <c>featureLevel</c>, no <c>feature_level</c>)
    /// until the lead raises it to <see cref="M3"/>; the one constant of P1.
    /// </summary>
    public const int Current = 0;

    /// <summary>The level of M3: edits, reactions, threads, mentions, teams and channels, and the M3 HTTP routes.</summary>
    public const int M3 = 3;

    /// <summary>Whether this node announces M3 (<see cref="Level"/> ≥ <see cref="M3"/>).</summary>
    public bool AnnouncesM3 => Level >= M3;
}
