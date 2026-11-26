using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Yanki.Identity.Directory.Ldap;

/// <summary>
/// An LDAP search filter as a small tree. Every value that enters a filter goes through a leaf of this
/// tree and is escaped per RFC 4515 when the filter is rendered, so no code path builds a filter by
/// concatenating input. Attribute names and matching rule OIDs are constants of this module, checked
/// when a node is built.
/// </summary>
/// <remarks>
/// The tree, not only its text, crosses the <see cref="ILdapConnection"/> seam: the wire implementation
/// sends <see cref="ToString"/>, the test directory evaluates the tree.
/// </remarks>
internal abstract record LdapFilter
{
    /// <summary><c>LDAP_MATCHING_RULE_IN_CHAIN</c>: transitive (nested) group membership, Active Directory only.</summary>
    public const string InChainRule = "1.2.840.113556.1.4.1941";

    private LdapFilter()
    {
    }

    /// <summary><c>(&amp;...)</c> of the given filters; nulls are skipped.</summary>
    public static LdapFilter And(params LdapFilter?[] filters) =>
        new AndFilter([.. filters.Where(static f => f is not null).Cast<LdapFilter>()]);

    /// <summary><c>(attr=value)</c> with <paramref name="value"/> escaped.</summary>
    public static LdapFilter Equal(string attribute, string value) => new EqualFilter(CheckAttribute(attribute), value);

    /// <summary><c>(attr=\xx\xx...)</c>: a binary value (objectGUID, objectSid), every byte escaped.</summary>
    public static LdapFilter EqualBytes(string attribute, ReadOnlySpan<byte> value) =>
        new EqualBytesFilter(CheckAttribute(attribute), [.. value]);

    /// <summary><c>(attr:1.2.840.113556.1.4.1941:=dn)</c>: <paramref name="distinguishedName"/> is escaped like any value.</summary>
    public static LdapFilter InChain(string attribute, string distinguishedName) =>
        new InChainFilter(CheckAttribute(attribute), distinguishedName);

    /// <summary>
    /// A complete filter written by an administrator in the source configuration (never user input),
    /// validated by <see cref="IsWellFormedRawFilter"/> when the configuration is stored.
    /// </summary>
    public static LdapFilter Raw(string filter) =>
        IsWellFormedRawFilter(filter)
            ? new RawFilter(filter)
            : throw new ArgumentException("The configured LDAP filter is not a single parenthesized filter.", nameof(filter));

    /// <summary>
    /// True when <paramref name="filter"/> is one parenthesized filter with balanced parentheses and no
    /// NUL. A light structural check: the directory parses it, this only keeps a configuration mistake
    /// from changing the meaning of the surrounding <c>(&amp;...)</c>.
    /// </summary>
    public static bool IsWellFormedRawFilter(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter) || filter.Length > 4096 || filter[0] != '(' || filter[^1] != ')' || filter.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        int depth = 0;
        for (int i = 0; i < filter.Length; i++)
        {
            char c = filter[i];
            if (c == '\\')
            {
                i++; // escaped character, never a parenthesis
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth < 0 || (depth == 0 && i != filter.Length - 1))
                {
                    return false;
                }
            }
        }

        return depth == 0;
    }

    /// <summary>Escapes a string assertion value per RFC 4515 section 3: <c>* ( ) \ NUL</c> and every non-ASCII byte of its UTF-8 form.</summary>
    public static string EscapeValue(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var builder = new StringBuilder(value.Length + 8);
        foreach (byte b in Encoding.UTF8.GetBytes(value))
        {
            if (b is (byte)'*' or (byte)'(' or (byte)')' or (byte)'\\' or 0 or >= 0x80)
            {
                AppendEscaped(builder, b);
            }
            else
            {
                builder.Append((char)b);
            }
        }

        return builder.ToString();
    }

    /// <summary>Escapes every byte of a binary assertion value as <c>\xx</c>.</summary>
    public static string EscapeBytes(ReadOnlySpan<byte> value)
    {
        var builder = new StringBuilder(value.Length * 3);
        foreach (byte b in value)
        {
            AppendEscaped(builder, b);
        }

        return builder.ToString();
    }

    private static void AppendEscaped(StringBuilder builder, byte b) =>
        builder.Append('\\').Append(b.ToString("x2", CultureInfo.InvariantCulture));

    private static string CheckAttribute(string attribute)
    {
        ArgumentException.ThrowIfNullOrEmpty(attribute);
        if (!char.IsAsciiLetter(attribute[0]) || !attribute.All(static c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        {
            throw new ArgumentException("Not an LDAP attribute description.", nameof(attribute));
        }

        return attribute;
    }

    /// <summary>All of the children must match.</summary>
    internal sealed record AndFilter(ImmutableArray<LdapFilter> Filters) : LdapFilter
    {
        public override string ToString() =>
            Filters.Length == 1 ? Filters[0].ToString() : "(&" + string.Concat(Filters.Select(static f => f.ToString())) + ")";
    }

    /// <summary>Equality match on a string value.</summary>
    internal sealed record EqualFilter(string Attribute, string Value) : LdapFilter
    {
        public override string ToString() => "(" + Attribute + "=" + EscapeValue(Value) + ")";
    }

    /// <summary>Equality match on a binary value.</summary>
    internal sealed record EqualBytesFilter(string Attribute, ImmutableArray<byte> Value) : LdapFilter
    {
        public override string ToString() => "(" + Attribute + "=" + EscapeBytes(Value.AsSpan()) + ")";
    }

    /// <summary>Transitive membership in the group <see cref="DistinguishedName"/>.</summary>
    internal sealed record InChainFilter(string Attribute, string DistinguishedName) : LdapFilter
    {
        public override string ToString() => "(" + Attribute + ":" + InChainRule + ":=" + EscapeValue(DistinguishedName) + ")";
    }

    /// <summary>An administrator's filter, passed through unchanged.</summary>
    internal sealed record RawFilter(string Filter) : LdapFilter
    {
        public override string ToString() => Filter;
    }
}
