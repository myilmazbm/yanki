namespace Yanki.Core.Identity;

/// <summary>
/// Protects the few secrets an identity source cannot do without (bind password of an untrusted
/// forest, OIDC client secret) so they can be stored in <c>identity_sources.config</c> (decision K6).
/// </summary>
/// <remarks>
/// The production implementation uses DPAPI-NG with the nodes' security group as protection
/// descriptor (<c>SID=&lt;group SID&gt;</c>, see <c>docs/operations.md</c> §2), so every node can
/// unprotect and nothing else can. Called by the admin API when a source is written and by the
/// directory and OIDC code when a secret is used. Neither the secret nor the blob is ever logged.
/// </remarks>
public interface ISecretProtector
{
    /// <summary>Encrypts <paramref name="secret"/> and returns a self-describing text blob for the JSON config.</summary>
    string Protect(string secret);

    /// <summary>Decrypts a blob produced by <see cref="Protect"/>.</summary>
    /// <exception cref="System.Security.Cryptography.CryptographicException">The blob is invalid or this node may not decrypt it.</exception>
    string Unprotect(string protectedSecret);
}
