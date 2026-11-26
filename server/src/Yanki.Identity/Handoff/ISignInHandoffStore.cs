using Yanki.Core.Domain;

namespace Yanki.Identity.Handoff;

/// <summary>What a redeemed hand-over code stands for.</summary>
/// <param name="UserId">The user to issue the session for.</param>
/// <param name="AuthMethod">How the identity was proven when the code was created.</param>
public sealed record SignInHandoffRedemption(Guid UserId, SessionAuthMethod AuthMethod);

/// <summary>
/// One-time codes that hand a sign-in completed in the system browser to the native client that
/// started it (decision K3), on any node. Table <c>sign_in_handoffs</c>. Implemented here
/// (<see cref="SqlSignInHandoffStore"/>); used by the OIDC sign-in (m1-oidc), which also schedules
/// <see cref="PurgeExpiredAsync"/>.
/// </summary>
public interface ISignInHandoffStore
{
    /// <summary>Longest lifetime a code may be given.</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(5);

    /// <summary>Creates a code and returns it; only its SHA-256 hash is stored. The code is a secret: never logged.</summary>
    /// <param name="userId">The user the code signs in.</param>
    /// <param name="authMethod">How the identity was proven.</param>
    /// <param name="clientBinding">
    /// What the redeeming client must present again, exactly (for OIDC: the PKCE S256 challenge the
    /// native client sent when it started; the redeemer recomputes it from its verifier). 1–128 characters.
    /// </param>
    /// <param name="lifetime">Seconds, not minutes; at most <see cref="MaxLifetime"/>.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    ValueTask<string> CreateAsync(Guid userId, SessionAuthMethod authMethod, string clientBinding, TimeSpan lifetime, CancellationToken cancellationToken);

    /// <summary>
    /// Redeems a code. The first attempt consumes the code whatever its outcome, so a code works at
    /// most once and an intercepted code presented with the wrong binding is burnt for its owner too.
    /// </summary>
    /// <returns>The hand-over, or null when the code is unknown, expired, already consumed or bound to another client.</returns>
    ValueTask<SignInHandoffRedemption?> RedeemAsync(string code, string clientBinding, CancellationToken cancellationToken);

    /// <summary>Deletes codes that expired before now.</summary>
    /// <returns>The number of rows deleted.</returns>
    ValueTask<int> PurgeExpiredAsync(CancellationToken cancellationToken);
}
