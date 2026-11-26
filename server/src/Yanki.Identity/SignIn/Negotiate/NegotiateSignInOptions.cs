namespace Yanki.Identity.SignIn.Negotiate;

/// <summary>Negotiate/Kerberos sign-in, section <see cref="IdentityConfigurationSections.Negotiate"/> (decision K5).</summary>
public sealed class NegotiateSignInOptions
{
    /// <summary>Whether <c>/api/v1/auth/negotiate</c> answers at all (404 when off).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Accept a Negotiate handshake that completed with NTLM. Off by default: only Kerberos signs in. A
    /// client that reaches the node by IP address, by a name without an SPN, or from outside the domain
    /// falls back to NTLM and is refused (403) unless this is on. For a lab or as an explicit fallback;
    /// the method of every sign-in is in the log and the audit row.
    /// </summary>
    public bool AllowNtlm { get; set; }
}
