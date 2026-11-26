namespace Yanki.Core.Identity;

/// <summary>
/// Protects the few secrets an identity source cannot do without (bind password of an untrusted
/// forest, OIDC client secret) so they can be stored in <c>identity_sources.config</c> (decision K6).
/// </summary>
/// <remarks>
/// <para>Implemented by Yanki.Identity (<c>Secrets</c>, m1-foundation) on the cluster's ASP.NET Data
/// Protection key ring, which lives in SQL and is encrypted with DPAPI-NG to the configured
/// protection descriptor (the nodes' security group). Called by the admin API when a source is
/// written and by the directory and OIDC code when a secret is used.</para>
/// <para>Both operations can block on a domain controller the first time a key is used, hence
/// asynchronous. Without a configured descriptor outside Development they fail with
/// <see cref="InvalidOperationException"/> naming the missing setting (<c>yanki doctor</c> reports it
/// as the <c>keyring</c> check). Neither the secret nor the blob is ever logged.</para>
/// </remarks>
public interface ISecretProtector
{
    /// <summary>Encrypts <paramref name="secret"/> and returns a self-describing text blob for the JSON config.</summary>
    /// <exception cref="InvalidOperationException">Secret protection is not configured on this node.</exception>
    ValueTask<string> ProtectAsync(string secret, CancellationToken cancellationToken);

    /// <summary>Decrypts a blob produced by <see cref="ProtectAsync"/> on any node of the cluster.</summary>
    /// <exception cref="InvalidOperationException">Secret protection is not configured on this node.</exception>
    /// <exception cref="System.Security.Cryptography.CryptographicException">The blob is invalid or this node may not decrypt it.</exception>
    ValueTask<string> UnprotectAsync(string protectedSecret, CancellationToken cancellationToken);
}
