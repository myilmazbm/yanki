using System.Security.Cryptography;
using System.Text;

namespace Yanki.Identity.SignIn.Ldap;

/// <summary>
/// The user name of the LDAP form, accepted only as a user principal name (<c>user@suffix</c>). The
/// suffix is the only thing that selects an identity source, and only among the configured ones (the
/// verifier routes; an unknown suffix contacts nothing). This gate makes sure no input can be read as
/// a server, a URL, an address or an LDAP filter fragment before it gets there: no <c>DOMAIN\user</c>,
/// no <c>ldap://</c>, no port, no IP literal, no filter metacharacters, no whitespace or control
/// characters.
/// </summary>
internal sealed class LdapSignInName
{
    /// <summary>Longest name accepted (characters, after trimming).</summary>
    public const int MaxLength = 256;

    /// <summary>Longest DNS label of the suffix.</summary>
    private const int MaxLabelLength = 63;

    private LdapSignInName(string userPrincipalName, string key)
    {
        UserPrincipalName = userPrincipalName;
        Key = key;
    }

    /// <summary>The name as typed, trimmed; what the verifier binds with. Personal data: never logged.</summary>
    public string UserPrincipalName { get; }

    /// <summary>
    /// Upper-case hex SHA-256 of the lower-cased name (64 characters): the per-user rate limit partition
    /// and the audit target, so neither keeps what was typed.
    /// </summary>
    public string Key { get; }

    /// <summary>Never prints the name.</summary>
    public override string ToString() => $"LdapSignInName {{ Key = {Key} }}";

    /// <summary>Accepts <paramref name="raw"/> if it is a plausible UPN.</summary>
    public static bool TryParse(string? raw, [NotNullWhen(true)] out LdapSignInName? name)
    {
        name = null;
        if (raw is null)
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (trimmed.Length is 0 or > MaxLength)
        {
            return false;
        }

        int at = trimmed.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0 || at == trimmed.Length - 1 || trimmed.IndexOf('@', at + 1) >= 0)
        {
            return false;
        }

        if (!IsLocalPart(trimmed.AsSpan(0, at)) || !IsSuffix(trimmed.AsSpan(at + 1)))
        {
            return false;
        }

        name = new LdapSignInName(trimmed, KeyOf(trimmed));
        return true;
    }

    /// <summary>The <see cref="Key"/> of a name (exposed for tests and for a name that failed to parse).</summary>
    public static string KeyOf(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name.Trim().ToLowerInvariant())));
    }

    private static bool IsLocalPart(ReadOnlySpan<char> local)
    {
        foreach (char c in local)
        {
            // RFC 4515 metacharacters (* ( ) \ NUL), path and scheme separators, quoting and every
            // whitespace or control character are refused outright; the verifier still escapes the rest.
            if (char.IsControl(c) || char.IsWhiteSpace(c) || char.IsSurrogate(c) || c is '*' or '(' or ')' or '\\' or '/' or ':' or '"' or '<' or '>' or ',' or ';' or '=' or '[' or ']')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A DNS name of letters, digits and hyphens whose last label is not numeric (no IP literal).</summary>
    private static bool IsSuffix(ReadOnlySpan<char> suffix)
    {
        if (suffix.IsEmpty || suffix[^1] == '.')
        {
            return false;
        }

        bool lastLabelHasLetter = false;
        int labelLength = 0;
        char previous = '.';
        foreach (char c in suffix)
        {
            if (c == '.')
            {
                if (labelLength == 0 || previous == '-')
                {
                    return false;
                }

                labelLength = 0;
                lastLabelHasLetter = false;
            }
            else if (char.IsAsciiLetterOrDigit(c) || c == '-')
            {
                if (c == '-' && labelLength == 0)
                {
                    return false;
                }

                labelLength++;
                if (labelLength > MaxLabelLength)
                {
                    return false;
                }

                lastLabelHasLetter |= char.IsAsciiLetter(c);
            }
            else
            {
                return false;
            }

            previous = c;
        }

        return previous != '-' && lastLabelHasLetter;
    }
}
