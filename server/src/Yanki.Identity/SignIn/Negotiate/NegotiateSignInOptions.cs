namespace Yanki.Identity.SignIn.Negotiate;

/// <summary>Negotiate/Kerberos sign-in, section <see cref="IdentityConfigurationSections.Negotiate"/> (decision K5).</summary>
public sealed class NegotiateSignInOptions
{
    /// <summary>Whether <c>/api/v1/auth/negotiate</c> answers at all (404 when off).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Accept a Negotiate handshake that completes with NTLM. Off by default: only Kerberos signs in. A
    /// client that reaches the node by IP address, by a name without an SPN, or from outside the domain
    /// falls back to NTLM and is refused (403) unless this is on. While it is off, an NTLM token is
    /// refused before it reaches SSPI, so it never makes the server ask a domain controller to check a
    /// password. For a lab or as an explicit fallback; the method of every sign-in is in the log and the
    /// audit row.
    /// </summary>
    public bool AllowNtlm { get; set; }

    /// <summary>
    /// Handshakes that failed inside SSPI one client address may cause inside
    /// <see cref="ClientAddressWindow"/>, on one node, before its tokens are no longer passed to SSPI (429).
    /// A failed NTLM handshake is a wrong password at the domain controller, so with
    /// <see cref="AllowNtlm"/> on this (with <see cref="MaxConcurrentHandshakesPerClientAddress"/>) is what
    /// bounds password guessing and lockouts through this endpoint. Tokens refused before SSPI (NTLM while
    /// it is off) do not use it up: they never reach a domain controller.
    /// </summary>
    public int MaxFailuresPerClientAddress { get; set; } = 10;

    /// <summary>
    /// Handshake legs of one client address inside SSPI at the same time, on one node; one more gets 429
    /// at once. A failure is only known once its leg returns, so without this many legs sent together
    /// would all pass the failure limit: at most <see cref="MaxFailuresPerClientAddress"/> plus this
    /// many less one fail inside SSPI per window.
    /// </summary>
    public int MaxConcurrentHandshakesPerClientAddress { get; set; } = 4;

    /// <summary>Sliding window of <see cref="MaxFailuresPerClientAddress"/>.</summary>
    public TimeSpan ClientAddressWindow { get; set; } = TimeSpan.FromMinutes(5);
}
