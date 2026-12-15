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
    /// <c>featureLevel</c>, no <c>feature_level</c>) until wave 1 of M3 was merged, <see cref="M3"/> until wave 1 of M4
    /// was merged (docs/m4-plan.md T14, m4-level4), and <see cref="M4"/> until wave 1 of M5 was merged (docs/m5-plan.md T16,
    /// m5-level5).
    /// </summary>
    public const int Current = M5;

    /// <summary>The level of M3: edits, reactions, threads, mentions, teams and channels, and the M3 HTTP routes.</summary>
    public const int M3 = 3;

    /// <summary>
    /// The level of M4: file messages, uploads, downloads, the group rename and the M4 fields of <c>Welcome.limits</c>
    /// (docs/protocol.md "M4: dosyalar"). Defined by m4-contracts; <see cref="Current"/> from m4-level4 (docs/m4-plan.md
    /// T14) until m5-level5. A node at this level refuses a mesh peer below it (<c>MeshHandshake.Validate</c>), as an M3 node refuses an
    /// M2 node: a cluster runs one build ("Duyuru ve sürüm uyumu (T8)").
    /// </summary>
    public const int M4 = 4;

    /// <summary>
    /// The level of M5: calls, meetings, devices and push, the call hint, the call card and the M5 fields of
    /// <c>Welcome.limits</c> (docs/protocol.md "Düzey 5 (T16)"). Defined by m5-contracts; <see cref="Current"/> since
    /// m5-level5 (docs/m5-plan.md T16). A node at this level refuses a mesh peer below it, as an M4 node refuses an M3 one.
    /// </summary>
    public const int M5 = 5;

    /// <summary>Whether this node announces M3 (<see cref="Level"/> ≥ <see cref="M3"/>).</summary>
    public bool AnnouncesM3 => Level >= M3;

    /// <summary>Whether this node announces M4 (<see cref="Level"/> ≥ <see cref="M4"/>): it fills the M4 fields of <c>Welcome.limits</c>.</summary>
    public bool AnnouncesM4 => Level >= M4;

    /// <summary>Whether this node announces M5 (<see cref="Level"/> ≥ <see cref="M5"/>): it fills the M5 fields of <c>Welcome.limits</c>.</summary>
    public bool AnnouncesM5 => Level >= M5;
}
