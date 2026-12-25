namespace Yanki.Core.Domain;

/// <summary>
/// M5 (T15 b): one W3C web push subscription. It belongs to a session (and through the session to a person and a
/// device): removed at sign-out, at revocation of the session, when the push service says it is gone, and with the
/// session's row (cascade). One row per endpoint: registering an endpoint again replaces its row. Table
/// <c>web_push_subscriptions</c>; written and read only through <c>Yanki.Core.Push.IPushSubscriptionStore</c>.
/// </summary>
/// <remarks>The endpoint and the keys are personal data of a kind: never logged, never in a metric or an error text.</remarks>
public sealed class WebPushSubscription
{
    /// <summary>Clustered primary key, sequential GUID.</summary>
    public Guid Id { get; set; }

    /// <summary>The person (the session's user, copied so that the push rule finds a person's subscriptions with one seek).</summary>
    public Guid UserId { get; set; }

    /// <summary>The session that registered it.</summary>
    public Guid SessionId { get; set; }

    /// <summary>The push service's URL: <c>https</c>, at most 2048 ASCII characters.</summary>
    public string Endpoint { get; set; } = string.Empty;

    /// <summary>SHA-256 of <see cref="Endpoint"/>'s ASCII bytes, computed by SQL Server (persisted); the unique key.</summary>
    public byte[] EndpointHash { get; set; } = [];

    /// <summary>The browser's public key: 65 bytes, an uncompressed P-256 point.</summary>
    public byte[] P256dh { get; set; } = [];

    /// <summary>The authentication secret: 16 bytes.</summary>
    public byte[] Auth { get; set; } = [];

    /// <summary>When the row was written (or last replaced).</summary>
    public DateTime RegisteredAt { get; set; }
}

/// <summary>
/// M5 (m5-schema): a secret the cluster shares (a media node's API secret, the web push private key), stored as a blob
/// of the existing key ring (<c>Yanki.Core.Identity.ISecretProtector</c>, DPAPI-NG to the nodes' group) so that every
/// node that runs under an account of that group can read it. Never a setting, never logged. Table
/// <c>cluster_secrets</c>; written and read only through <c>Yanki.Core.Media.IMediaNodeKeyStore</c> and
/// <c>Yanki.Core.Push.IWebPushKeyStore</c>.
/// </summary>
public sealed class ClusterSecret
{
    /// <summary>The slot: <c>media-node:&lt;node name&gt;</c>, <c>web-push</c>, or <c>chat-lineage</c> (no secret: the lineage of <c>/sync</c>, <see cref="Yanki.Core.Data.IHistoryLineageStore"/>). Primary key.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// The non-secret half that belongs with the secret (a media node's API key, the web push public key), so that it
    /// can be read without the key ring; null when the slot has none.
    /// </summary>
    public string? PublicPart { get; set; }

    /// <summary>The protected blob (the key ring's text form). Bound to <see cref="Name"/>: a blob copied into another slot does not read.</summary>
    public string ProtectedValue { get; set; } = string.Empty;

    /// <summary>When the slot was last written.</summary>
    public DateTime UpdatedAt { get; set; }
}
