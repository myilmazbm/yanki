using System.Security.Claims;
using System.Security.Principal;
using Yanki.Core.Domain;

namespace Yanki.Identity.SignIn.Negotiate;

/// <summary>
/// What the sign-in needs from a completed Negotiate handshake: the security package that actually
/// authenticated (Kerberos or NTLM) and the user's primary SID. Group SIDs and <c>sIDHistory</c> are
/// never read: the user is matched by the primary SID only (<c>docs/m1-plan.md</c> section 5, item 3).
/// </summary>
/// <param name="Method"><see cref="SessionAuthMethod.Kerberos"/>, <see cref="SessionAuthMethod.Ntlm"/>, or <see cref="SessionAuthMethod.Unknown"/> for any other package name.</param>
/// <param name="Package">The package name as the identity reports it (for the log; never secret).</param>
/// <param name="Sid">Primary SID in string form, or null when the identity carries none.</param>
internal readonly record struct NegotiatedIdentity(SessionAuthMethod Method, string? Package, string? Sid)
{
    /// <summary>Reads <paramref name="principal"/> as the Negotiate handler produced it.</summary>
    /// <remarks>
    /// On Windows the handler returns a <see cref="WindowsIdentity"/> whose
    /// <see cref="IIdentity.AuthenticationType"/> is the negotiated package (<c>Kerberos</c> or
    /// <c>NTLM</c>, never <c>Negotiate</c> after a completed handshake) and whose
    /// <see cref="WindowsIdentity.User"/> is the primary SID. Any other identity is read through the
    /// same <see cref="IIdentity.AuthenticationType"/> and its <see cref="ClaimTypes.PrimarySid"/> claim.
    /// </remarks>
    public static NegotiatedIdentity From(ClaimsPrincipal? principal)
    {
        IIdentity? identity = principal?.Identity;
        if (identity is not { IsAuthenticated: true })
        {
            return new NegotiatedIdentity(SessionAuthMethod.Unknown, null, null);
        }

        string? package = identity.AuthenticationType;
        SessionAuthMethod method =
            string.Equals(package, "Kerberos", StringComparison.OrdinalIgnoreCase) ? SessionAuthMethod.Kerberos
            : string.Equals(package, "NTLM", StringComparison.OrdinalIgnoreCase) ? SessionAuthMethod.Ntlm
            : SessionAuthMethod.Unknown;

        string? sid = OperatingSystem.IsWindows() && identity is WindowsIdentity windows
            ? windows.User?.Value
            : (identity as ClaimsIdentity)?.FindFirst(ClaimTypes.PrimarySid)?.Value;

        return new NegotiatedIdentity(method, package, IsSid(sid) ? sid : null);
    }

    private static bool IsSid(string? value) =>
        value is { Length: > 4 and <= 184 } && value.StartsWith("S-1-", StringComparison.Ordinal);
}
