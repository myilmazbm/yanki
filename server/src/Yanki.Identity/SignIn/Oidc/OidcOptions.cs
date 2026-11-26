namespace Yanki.Identity.SignIn.Oidc;

/// <summary>
/// <c>Yanki:Identity:Oidc</c> — node settings of the OIDC sign-in (decision K3). What differs per provider
/// (issuer, client, claim) lives in the identity source's config, not here.
/// </summary>
public sealed class OidcOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = IdentityConfigurationSections.Oidc;

    /// <summary>
    /// How long a started sign-in may take at the provider before its state is refused (the user types a
    /// password, maybe a second factor). Bounded to 1–30 minutes.
    /// </summary>
    public TimeSpan StateLifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Lifetime of the one-time hand-over code a native client redeems; seconds, not minutes, and never
    /// more than <c>ISignInHandoffStore.MaxLifetime</c>.
    /// </summary>
    public TimeSpan HandoffLifetime { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Clock skew accepted on <c>exp</c>, <c>nbf</c> and <c>iat</c> of an id token. Bounded to 0–5 minutes.</summary>
    public TimeSpan ClockSkew { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long provider metadata and signing keys are cached before they are fetched again.</summary>
    public TimeSpan MetadataRefreshInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Shortest time between two forced metadata fetches of one source. A token signed with an unknown key
    /// forces a fetch (the provider rotated its keys); this bounds how often a stream of bad tokens can make
    /// the node call the provider.
    /// </summary>
    public TimeSpan MinimumForcedRefreshInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Timeout of each call to the provider (metadata, keys, token endpoint).</summary>
    public TimeSpan BackchannelTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How often expired hand-over codes are deleted from <c>sign_in_handoffs</c>.</summary>
    public TimeSpan HandoffPurgeInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The redirect URIs a native client may ask the hand-over code to be delivered to, compared
    /// exactly (ordinal, whole string). Empty: native sign-in is refused. Example: <c>yanki://auth/oidc</c>.
    /// </summary>
    public string[] NativeRedirectUris { get; set; } = [];

    /// <summary>Local path a browser is sent to after a successful sign-in when it did not ask for another one.</summary>
    public string BrowserReturnPath { get; set; } = "/";
}
