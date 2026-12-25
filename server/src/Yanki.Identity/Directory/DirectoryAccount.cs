using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Yanki.Identity.Directory.Ldap;

namespace Yanki.Identity.Directory;

/// <summary>
/// A user object as read from Active Directory, already decoded. Personal data: never logged; only
/// <see cref="ObjectGuid"/> appears in logs and reports.
/// </summary>
/// <param name="ObjectGuid">The immutable key (<c>users.external_id</c>).</param>
/// <param name="Sid">Primary SID in string form, null when absent; <c>sIDHistory</c> is never read.</param>
/// <param name="Upn">userPrincipalName as the directory spells it, null when absent.</param>
/// <param name="DisplayName">Display name with fallbacks (given name + surname, cn, UPN).</param>
/// <param name="Email">mail, null when absent.</param>
/// <param name="Title">title.</param>
/// <param name="Department">department.</param>
/// <param name="Disabled">userAccountControl ACCOUNTDISABLE, or accountExpires at or before the time of the read.</param>
internal sealed record DirectoryAccount(
    Guid ObjectGuid,
    string? Sid,
    string? Upn,
    string DisplayName,
    string? Email,
    string? Title,
    string? Department,
    bool Disabled)
{
    /// <summary>The attributes a user search asks for.</summary>
    public static readonly ImmutableArray<string> Attributes =
    [
        DirectoryAttributes.ObjectGuid, DirectoryAttributes.ObjectSid, DirectoryAttributes.UserPrincipalName,
        DirectoryAttributes.DisplayName, DirectoryAttributes.GivenName, DirectoryAttributes.Surname,
        DirectoryAttributes.CommonName, DirectoryAttributes.Mail, DirectoryAttributes.Title,
        DirectoryAttributes.Department, DirectoryAttributes.UserAccountControl, DirectoryAttributes.AccountExpires,
    ];

    /// <summary>userAccountControl ACCOUNTDISABLE.</summary>
    internal const int AccountDisableFlag = 0x2;

    /// <summary>One of the two accountExpires values that mean "never" (a new account has it); the other is 0.</summary>
    internal const long NeverExpires = long.MaxValue;

    /// <summary>The external id stored for this account: the objectGUID in "D" form, lower case.</summary>
    public string ExternalId => FormatExternalId(ObjectGuid);

    /// <summary>Prints the key and the disabled flag only.</summary>
    public override string ToString() => $"DirectoryAccount {{ ObjectGuid = {ObjectGuid}, Disabled = {Disabled} }}";

    /// <summary>The canonical external id of an objectGUID.</summary>
    public static string FormatExternalId(Guid objectGuid) => objectGuid.ToString("D", CultureInfo.InvariantCulture);

    /// <summary>Decodes an entry; null when it has no usable objectGUID (not a directory object we can key).</summary>
    /// <param name="entry">The entry as read.</param>
    /// <param name="now">
    /// The node's time at the read. The directory changes nothing on an account whose expiry date passes, so the
    /// date is compared on every read.
    /// </param>
    public static DirectoryAccount? FromEntry(LdapEntry entry, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (First(entry, DirectoryAttributes.ObjectGuid) is not { Length: 16 } guidBytes)
        {
            return null;
        }

        string? upn = Text(entry, DirectoryAttributes.UserPrincipalName);
        string? displayName = Text(entry, DirectoryAttributes.DisplayName);
        if (displayName is null)
        {
            string? given = Text(entry, DirectoryAttributes.GivenName);
            string? surname = Text(entry, DirectoryAttributes.Surname);
            displayName = given is not null || surname is not null
                ? string.Join(' ', new[] { given, surname }.Where(static p => p is not null))
                : Text(entry, DirectoryAttributes.CommonName) ?? upn ?? string.Empty;
        }

        string? sid = First(entry, DirectoryAttributes.ObjectSid) is { } sidBytes ? SecurityIdentifiers.TryFormat(sidBytes) : null;
        int uac = int.TryParse(Text(entry, DirectoryAttributes.UserAccountControl), NumberStyles.Integer, CultureInfo.InvariantCulture, out int flags)
            ? flags
            : 0;

        return new DirectoryAccount(
            new Guid(guidBytes),
            sid,
            upn,
            displayName,
            Text(entry, DirectoryAttributes.Mail),
            Text(entry, DirectoryAttributes.Title),
            Text(entry, DirectoryAttributes.Department),
            (uac & AccountDisableFlag) != 0 || IsExpired(entry, now));
    }

    /// <summary>
    /// Whether accountExpires (a FILETIME) lies at or before <paramref name="now"/>. Compared as file times: a stored
    /// value may lie beyond what <see cref="DateTimeOffset"/> can hold. An absent attribute (a global catalog does not
    /// hold it) says nothing about the account and does not count as expired.
    /// </summary>
    private static bool IsExpired(LdapEntry entry, DateTimeOffset now) =>
        long.TryParse(Text(entry, DirectoryAttributes.AccountExpires), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long expires) &&
        expires is not (0 or NeverExpires) &&
        expires <= now.ToFileTime();

    private static byte[]? First(LdapEntry entry, string attribute) =>
        entry.Attributes.TryGetValue(attribute, out IReadOnlyList<byte[]>? values) && values.Count > 0 ? values[0] : null;

    private static string? Text(LdapEntry entry, string attribute) =>
        First(entry, attribute) is { } bytes && Encoding.UTF8.GetString(bytes).Trim() is { Length: > 0 } text ? text : null;
}

/// <summary>LDAP attribute names this module reads or filters on.</summary>
internal static class DirectoryAttributes
{
    public const string ObjectGuid = "objectGUID";
    public const string ObjectSid = "objectSid";
    public const string ObjectClass = "objectClass";
    public const string ObjectCategory = "objectCategory";
    public const string UserPrincipalName = "userPrincipalName";
    public const string DisplayName = "displayName";
    public const string GivenName = "givenName";
    public const string Surname = "sn";
    public const string CommonName = "cn";
    public const string Mail = "mail";
    public const string Title = "title";
    public const string Department = "department";
    public const string UserAccountControl = "userAccountControl";
    public const string AccountExpires = "accountExpires";
    public const string MemberOf = "memberOf";
}

/// <summary>Binary and string forms of a Windows SID, without the Windows-only <c>SecurityIdentifier</c>.</summary>
internal static class SecurityIdentifiers
{
    private const int MaxSubAuthorities = 15;

    /// <summary><c>S-1-5-21-...</c> from the binary form, or null when malformed.</summary>
    public static string? TryFormat(ReadOnlySpan<byte> sid)
    {
        if (sid.Length < 8 || sid[0] != 1)
        {
            return null;
        }

        int count = sid[1];
        if (count > MaxSubAuthorities || sid.Length != 8 + (4 * count))
        {
            return null;
        }

        ulong authority = 0;
        for (int i = 2; i < 8; i++)
        {
            authority = (authority << 8) | sid[i];
        }

        var builder = new StringBuilder("S-1-");
        builder.Append(authority.ToString(CultureInfo.InvariantCulture));
        for (int i = 0; i < count; i++)
        {
            uint sub = BinaryPrimitives.ReadUInt32LittleEndian(sid.Slice(8 + (4 * i), 4));
            builder.Append('-').Append(sub.ToString(CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    /// <summary>The binary form of <c>S-1-...</c>, or null when <paramref name="sid"/> is not a valid SID string.</summary>
    public static byte[]? TryParse(string? sid)
    {
        if (sid is null || sid.Length > 184 || !sid.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string[] parts = sid[4..].Split('-');
        if (parts.Length < 2 || parts.Length - 1 > MaxSubAuthorities ||
            !ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out ulong authority) || authority > 0xFFFF_FFFF_FFFF)
        {
            return null;
        }

        byte[] bytes = new byte[8 + (4 * (parts.Length - 1))];
        bytes[0] = 1;
        bytes[1] = (byte)(parts.Length - 1);
        for (int i = 7; i >= 2; i--)
        {
            bytes[i] = (byte)(authority & 0xFF);
            authority >>= 8;
        }

        for (int i = 1; i < parts.Length; i++)
        {
            if (!uint.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out uint sub))
            {
                return null;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8 + (4 * (i - 1)), 4), sub);
        }

        return bytes;
    }
}
