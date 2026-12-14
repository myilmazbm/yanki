namespace Yanki.Core.Push;

/// <summary>
/// M5 (T15 c): where the web push (VAPID) key pair lives: in SQL (<c>cluster_secrets</c>, slot <c>web-push</c>), the
/// private key protected by the existing key ring (DPAPI-NG to the nodes' group), so every node of the cluster whose
/// account is in that group reads it. Never in a settings file, a log, a metric or a diagnostic output.
/// </summary>
/// <remarks>
/// <para><b>Implemented by</b> m5-schema (<c>Yanki.Data.Secrets.SqlClusterSecretStore</c>). <b>Called by</b>
/// m5-push-core: the key generation verb (it makes the pair and calls <see cref="SetAsync"/>; a new pair invalidates
/// every subscription: clients subscribe again), the sender (<see cref="GetAsync"/>), and the announcement at
/// connection open (<see cref="GetPublicKeyAsync"/>, which needs no key ring).</para>
/// <para><b>Promises.</b> Reads are served from memory for at most 60 seconds, so a key set on one node reaches every
/// other node within a minute (and this node at once). <see cref="GetAsync"/> throws
/// <see cref="InvalidOperationException"/> when this node has no secret protection (no key ring descriptor outside
/// Development; <c>yanki doctor</c>'s <c>keyring</c> line) and
/// <see cref="System.Security.Cryptography.CryptographicException"/> when the stored blob cannot be read here (a node
/// outside the descriptor's group, a blob copied from another slot); neither message names the key.</para>
/// </remarks>
public interface IWebPushKeyStore
{
    /// <summary>The stored pair, or null when none was set.</summary>
    ValueTask<WebPushKeyPair?> GetAsync(CancellationToken cancellationToken);

    /// <summary>The stored public key (65 bytes), or null when none was set. Reads no secret.</summary>
    ValueTask<byte[]?> GetPublicKeyAsync(CancellationToken cancellationToken);

    /// <summary>Stores <paramref name="pair"/>, replacing any earlier pair.</summary>
    Task SetAsync(WebPushKeyPair pair, CancellationToken cancellationToken);
}

/// <summary>The web push (VAPID) key pair.</summary>
/// <param name="PublicKey">65 bytes, an uncompressed P-256 point.</param>
/// <param name="PrivateKey">32 bytes, the P-256 scalar. A secret.</param>
public sealed record WebPushKeyPair(byte[] PublicKey, byte[] PrivateKey)
{
    /// <summary>Never prints the private key.</summary>
    public override string ToString() => "WebPushKeyPair";
}
