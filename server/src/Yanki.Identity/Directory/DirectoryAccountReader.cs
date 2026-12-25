using System.Collections.Immutable;
using Yanki.Identity.Directory.Ldap;

namespace Yanki.Identity.Directory;

/// <summary>
/// The LDAP questions this module asks, above the <see cref="ILdapConnection"/> seam: paged user
/// search, single-user lookups and nested admin group membership. Every value that enters a filter
/// goes through <see cref="LdapFilter"/>.
/// </summary>
internal static class DirectoryAccountReader
{
    /// <summary>A guard against a server that keeps returning a cookie: no real directory has this many pages.</summary>
    private const int MaxPages = 100_000;

    /// <summary><c>(&amp;(objectCategory=person)(objectClass=user)&lt;admin filter&gt;)</c>.</summary>
    public static LdapFilter UserFilter(ActiveDirectorySourceConfig config, LdapFilter? match = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        return LdapFilter.And(
            LdapFilter.Equal(DirectoryAttributes.ObjectCategory, "person"),
            LdapFilter.Equal(DirectoryAttributes.ObjectClass, "user"),
            config.UserFilter is null ? null : LdapFilter.Raw(config.UserFilter),
            match);
    }

    /// <summary>
    /// Every user of the source, page by page: no pass skips an unchanged object, so an expiry date that passed since
    /// the last one is always seen. Entries without an objectGUID are counted as skipped, and accounts that came
    /// without accountExpires as <c>WithoutExpiry</c>.
    /// </summary>
    public static async Task<(List<DirectoryAccount> Accounts, int Skipped, int WithoutExpiry)> ReadAllUsersAsync(
        ILdapConnection connection,
        ActiveDirectorySourceConfig config,
        int pageSize,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var accounts = new List<DirectoryAccount>();
        int skipped = 0;
        int withoutExpiry = 0;
        var search = new LdapSearch(config.BaseDn, UserFilter(config), DirectoryAccount.Attributes, pageSize);
        await foreach (LdapEntry entry in SearchAllAsync(connection, search, cancellationToken))
        {
            if (DirectoryAccount.FromEntry(entry, timeProvider.GetUtcNow()) is { } account)
            {
                accounts.Add(account);
                if (!entry.Attributes.ContainsKey(DirectoryAttributes.AccountExpires))
                {
                    withoutExpiry++;
                }
            }
            else
            {
                skipped++;
            }
        }

        return (accounts, skipped, withoutExpiry);
    }

    /// <summary>objectGUIDs of the users that are members of <see cref="ActiveDirectorySourceConfig.AdminGroupDn"/>, nested groups included.</summary>
    public static async Task<HashSet<Guid>> ReadAdminMembersAsync(
        ILdapConnection connection,
        ActiveDirectorySourceConfig config,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var members = new HashSet<Guid>();
        if (config.AdminGroupDn is null)
        {
            return members;
        }

        var search = new LdapSearch(
            config.BaseDn,
            UserFilter(config, LdapFilter.InChain(DirectoryAttributes.MemberOf, config.AdminGroupDn)),
            [DirectoryAttributes.ObjectGuid],
            pageSize);
        await foreach (LdapEntry entry in SearchAllAsync(connection, search, cancellationToken))
        {
            if (entry.Attributes.TryGetValue(DirectoryAttributes.ObjectGuid, out IReadOnlyList<byte[]>? values) &&
                values.Count > 0 && values[0].Length == 16)
            {
                members.Add(new Guid(values[0]));
            }
        }

        return members;
    }

    /// <summary>The one user matching <paramref name="match"/>; null when none, or when the match is ambiguous.</summary>
    public static async Task<DirectoryAccount?> FindUserAsync(
        ILdapConnection connection,
        ActiveDirectorySourceConfig config,
        LdapFilter match,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var search = new LdapSearch(config.BaseDn, UserFilter(config, match), DirectoryAccount.Attributes, 2);
        LdapPage page = await connection.SearchPageAsync(search, null, cancellationToken);
        DateTimeOffset now = timeProvider.GetUtcNow();
        var accounts = page.Entries.Select(entry => DirectoryAccount.FromEntry(entry, now)).Where(static a => a is not null).ToList();
        return accounts.Count == 1 ? accounts[0] : null;
    }

    /// <summary>Whether the user is a (nested) member of the admin group.</summary>
    public static async Task<bool> IsAdminAsync(
        ILdapConnection connection,
        ActiveDirectorySourceConfig config,
        Guid objectGuid,
        CancellationToken cancellationToken)
    {
        if (config.AdminGroupDn is null)
        {
            return false;
        }

        var search = new LdapSearch(
            config.BaseDn,
            UserFilter(config, LdapFilter.And(
                LdapFilter.EqualBytes(DirectoryAttributes.ObjectGuid, objectGuid.ToByteArray()),
                LdapFilter.InChain(DirectoryAttributes.MemberOf, config.AdminGroupDn))),
            [DirectoryAttributes.ObjectGuid],
            1);
        LdapPage page = await connection.SearchPageAsync(search, null, cancellationToken);
        return page.Entries.Count > 0;
    }

    /// <summary>Match on the user principal name (as typed: the directory compares it case-insensitively).</summary>
    public static LdapFilter ByUpn(string upn) => LdapFilter.Equal(DirectoryAttributes.UserPrincipalName, upn);

    /// <summary>Match on objectGUID.</summary>
    public static LdapFilter ByObjectGuid(Guid objectGuid) =>
        LdapFilter.EqualBytes(DirectoryAttributes.ObjectGuid, objectGuid.ToByteArray());

    /// <summary>Match on the primary SID (never sIDHistory).</summary>
    public static LdapFilter BySid(ReadOnlySpan<byte> sid) => LdapFilter.EqualBytes(DirectoryAttributes.ObjectSid, sid);

    private static async IAsyncEnumerable<LdapEntry> SearchAllAsync(
        ILdapConnection connection,
        LdapSearch search,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ImmutableArray<byte>? cookie = null;
        for (int pages = 0; pages < MaxPages; pages++)
        {
            LdapPage page = await connection.SearchPageAsync(search, cookie, cancellationToken);
            foreach (LdapEntry entry in page.Entries)
            {
                yield return entry;
            }

            if (page.Cookie is not { IsDefaultOrEmpty: false } next)
            {
                yield break;
            }

            cookie = next;
        }

        throw new LdapOperationException(LdapFailure.Refused, 0, null);
    }
}
