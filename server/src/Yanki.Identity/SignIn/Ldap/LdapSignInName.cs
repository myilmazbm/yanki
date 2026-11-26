using System.Security.Cryptography;
using System.Text;

namespace Yanki.Identity.SignIn.Ldap;

/// <summary>
/// The user name of the LDAP form, accepted only as a user principal name (<c>user@suffix</c>). The
/// suffix is the only thing that selects an identity source, and only among the configured ones (the
/// verifier routes; an unknown suffix contacts nothing). This gate makes sure no input can be read as
/// a server, a URL, an address or an LDAP filter fragment before it gets there: no <c>DOMAIN\user</c>,
/// no <c>ldap://</c>, no port, no IP literal, no filter metacharacters, no whitespace or control
/// characters. The name is NFKC-normalized before it is checked, so a fullwidth or other compatibility
/// form is checked (and bound) as the plain character it stands for.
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

    /// <summary>The name as typed, trimmed and NFKC-normalized; what the verifier binds with. Personal data: never logged.</summary>
    public string UserPrincipalName { get; }

    /// <summary>
    /// Upper-case hex SHA-256 of the name folded the way Active Directory compares names (NFKC, so width
    /// is ignored; hiragana as katakana; lower case), 64 characters: the per-user rate limit partition
    /// and the audit target, so neither keeps what was typed, and no equivalent spelling of one account
    /// gets a count of its own.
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

        if (Normalize(raw) is not { Length: > 0 and <= MaxLength } trimmed)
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

        name = new LdapSignInName(trimmed, Hash(trimmed));
        return true;
    }

    /// <summary>The <see cref="Key"/> of a well-formed name (for tests); null when it does not parse.</summary>
    public static string? KeyOf(string name) => TryParse(name, out LdapSignInName? parsed) ? parsed.Key : null;

    /// <summary>NFKC of the trimmed name, or null when it is not valid UTF-16.</summary>
    private static string? Normalize(string raw)
    {
        string trimmed = raw.Trim();
        try
        {
            return trimmed.Normalize(NormalizationForm.FormKC).Trim();
        }
        catch (ArgumentException)
        {
            // A lone surrogate.
            return null;
        }
    }

    private static string Hash(string normalized)
    {
        // Active Directory matches names ignoring case, width and kana type; NFKC took care of width.
        Span<char> folded = normalized.Length <= MaxLength ? stackalloc char[normalized.Length] : new char[normalized.Length];
        int length = normalized.AsSpan().ToLowerInvariant(folded);
        for (int i = 0; i < length; i++)
        {
            if (folded[i] is >= 'ぁ' and <= 'ゖ')
            {
                folded[i] = (char)(folded[i] + 0x60);
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folded[..length].ToArray())));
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
