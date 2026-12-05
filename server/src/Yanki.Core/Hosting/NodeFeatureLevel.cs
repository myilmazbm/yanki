namespace Yanki.Core.Hosting;

/// <summary>
/// The feature level this node announces (docs/m3-plan.md P1; docs/protocol.md "Duyuru ve sürüm uyumu (T8)"): to clients
/// in <c>Welcome.featureLevel</c> (m3-hub) and to peers in <c>NodeHello.feature_level</c> (m3-search-query, which also
/// refuses a peer below <see cref="M3"/> once this node announces it). Singleton; registered by <c>Modules.AddModules</c>
/// with <see cref="Current"/> through <c>TryAdd</c>. It is not an operator option: tests raise it with the integration
/// tests' one helper (<c>Yanki.IntegrationTests.Host.FeatureLevelTestHost</c>, which replaces the registration).
/// </summary>
/// <remarks>
/// The level gates the announcement only (docs/m3-plan.md P19 b): a node accepts every request it implements, and
/// nothing in the product refuses a request because of the level (no <c>INVALID_FRAME</c> for an M3 body, no <c>404</c>
/// on an M3 route below <see cref="M3"/>). Packages do not gate on <see cref="AnnouncesM3"/>; its readers are the
/// announcement (<c>Welcome</c>, <c>NodeHello</c>) and the mesh's refusal of a peer below <see cref="M3"/> (P1). A
/// mixed-version cluster does not exist before v1; an older node's behaviour is imitated only by the reference server.
/// </remarks>
/// <param name="Level">The announced level; 0 announces nothing (an M2 node: the fields stay absent on the wire).</param>
public sealed record NodeFeatureLevel(int Level)
{
    /// <summary>
    /// The level every node of this build announces; the one constant of P1. It was 0 (M2's meaning: no
    /// <c>featureLevel</c>, no <c>feature_level</c>) until wave 1 of M3 was merged.
    /// </summary>
    public const int Current = M3;

    /// <summary>The level of M3: edits, reactions, threads, mentions, teams and channels, and the M3 HTTP routes.</summary>
    public const int M3 = 3;

    /// <summary>
    /// The level of M4: file messages, uploads, downloads and the M4 fields of <c>Welcome.limits</c> (docs/protocol.md
    /// "M4: dosyalar"). Defined by m4-contracts; <see cref="Current"/> moves to it in m4-level4 (docs/m4-plan.md T14),
    /// until then only a test announces it (the contract flows announce a flow's own level).
    /// </summary>
    public const int M4 = 4;

    /// <summary>Whether this node announces M3 (<see cref="Level"/> ≥ <see cref="M3"/>).</summary>
    public bool AnnouncesM3 => Level >= M3;

    /// <summary>Whether this node announces M4 (<see cref="Level"/> ≥ <see cref="M4"/>): it fills the M4 fields of <c>Welcome.limits</c>.</summary>
    public bool AnnouncesM4 => Level >= M4;
}
