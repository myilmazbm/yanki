using System.Text.RegularExpressions;

namespace Yanki.Identity.Directory.Ldap;

/// <summary>
/// Maps an LDAP result code and Active Directory's diagnostic text to an <see cref="LdapFailure"/>.
/// Pure, so the mapping is tested without a server; the diagnostic text itself is never kept.
/// </summary>
internal static partial class LdapErrorMapper
{
    /// <summary>RFC 4511 invalidCredentials.</summary>
    public const int InvalidCredentialsCode = 49;

    /// <summary>
    /// Maps <paramref name="resultCode"/> (an RFC 4511 result code or a client-side code of the
    /// Windows LDAP library) with the server's diagnostic message.
    /// </summary>
    public static LdapOperationException Map(int resultCode, string? serverMessage, Exception? inner = null)
    {
        string? subCode = SubCode(serverMessage);
        LdapFailure failure = resultCode switch
        {
            InvalidCredentialsCode => subCode switch
            {
                "533" or "701" => LdapFailure.AccountDisabled,
                "775" => LdapFailure.AccountLocked,
                "532" or "773" => LdapFailure.PasswordExpired,
                _ => LdapFailure.InvalidCredentials,
            },

            // busy, unavailable, server down, local error, timeout, connect error, client side timeout.
            51 or 52 or 81 or 82 or 85 or 91 or 3 => LdapFailure.Unavailable,
            _ => LdapFailure.Refused,
        };

        return new LdapOperationException(failure, resultCode, subCode, inner);
    }

    /// <summary>The <c>data xxx</c> sub-code Active Directory appends to a refused bind.</summary>
    public static string? SubCode(string? serverMessage)
    {
        if (string.IsNullOrEmpty(serverMessage))
        {
            return null;
        }

        Match match = DataCode().Match(serverMessage);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    [GeneratedRegex(@"\bdata ([0-9a-fA-F]{1,8})\b", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex DataCode();
}
