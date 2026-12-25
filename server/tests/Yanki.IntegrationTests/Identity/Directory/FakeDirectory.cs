using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;
using Yanki.Identity.Directory;
using Yanki.Identity.Directory.Ldap;

namespace Yanki.IntegrationTests.Identity.Directory;

/// <summary>A user object of the <see cref="FakeDirectory"/>.</summary>
internal sealed class FakeUser
{
    public Guid ObjectGuid { get; init; } = Guid.NewGuid();

    public string? Sid { get; set; }

    public string? Upn { get; set; }

    public string DisplayName { get; set; } = "Test User";

    public bool Disabled { get; set; }

    public bool Locked { get; set; }

    /// <summary>accountExpires as the directory stores it (a FILETIME); the default is what a new account has: never.</summary>
    public long AccountExpires { get; set; } = long.MaxValue;

    public string Password { get; set; } = "Correct-Horse-1";

    /// <summary>DNs of the groups the user is a direct member of.</summary>
    public List<string> MemberOf { get; } = [];
}

/// <summary>
/// An in-memory Active Directory behind the <see cref="ILdapConnector"/> seam: evaluates the filter tree
/// the module builds (users, UPN, objectGUID, objectSid, nested group membership), pages results, and
/// records every connection and search so the tests can check what was contacted and how.
/// </summary>
internal sealed class FakeDirectory : ILdapConnector
{
    // A domain SID of its own per instance: SIDs are unique across every source of the test database.
    private readonly string _domainSid = string.Create(
        CultureInfo.InvariantCulture,
        $"S-1-5-21-{Random.Shared.Next(1, int.MaxValue)}-{Random.Shared.Next(1, int.MaxValue)}-{Random.Shared.Next(1, int.MaxValue)}");

    private int _sidCounter = 1000;

    public List<FakeUser> Users { get; } = [];

    /// <summary>Nested groups: group DN to the DNs of the groups it is a member of.</summary>
    public Dictionary<string, List<string>> GroupParents { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Bind accounts of untrusted forests (K6): user name to password.</summary>
    public Dictionary<string, string> BindAccounts { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<(LdapConnectionPlan Plan, LdapCredential Credential)> Connections { get; } = [];

    public List<LdapSearch> Searches { get; } = [];

    public int PagesServed { get; private set; }

    /// <summary>When set, every connect fails with this.</summary>
    public LdapFailure? FailConnect { get; set; }

    /// <summary>When set, a search fails once this many pages have been served in total.</summary>
    public int? FailAfterPages { get; set; }

    /// <summary>
    /// Runs once, after the next page that ends a search (no further cookie) has been computed and before it is
    /// returned: lets a test act between a sync's read and its apply.
    /// </summary>
    public Func<Task>? AfterLastPage { get; set; }

    /// <summary>Answers like a global catalog, which does not hold accountExpires.</summary>
    public bool GlobalCatalog { get; set; }

    /// <summary>Evaluates an administrator's raw filter; default: matches everyone.</summary>
    public Func<FakeUser, string, bool>? RawFilter { get; set; }

    public FakeUser Add(string upn, bool disabled = false, params string[] groups)
    {
        var user = new FakeUser
        {
            Upn = upn,
            Sid = string.Create(CultureInfo.InvariantCulture, $"{_domainSid}-{_sidCounter++}"),
            DisplayName = "User " + upn.Split('@')[0],
            Disabled = disabled,
        };
        user.MemberOf.AddRange(groups);
        Users.Add(user);
        return user;
    }

    public ValueTask<ILdapConnection> ConnectAsync(LdapConnectionPlan plan, LdapCredential credential, CancellationToken cancellationToken)
    {
        lock (Connections)
        {
            Connections.Add((plan, credential));
        }

        if (FailConnect is { } failure)
        {
            throw new LdapOperationException(failure, failure == LdapFailure.Unavailable ? 81 : 49, null);
        }

        if (credential is LdapCredential.AccountCredential account)
        {
            if (BindAccounts.TryGetValue(account.UserName, out string? bindPassword))
            {
                if (bindPassword != account.Password)
                {
                    throw new LdapOperationException(LdapFailure.InvalidCredentials, 49, "52e");
                }
            }
            else
            {
                FakeUser? user = Users.FirstOrDefault(u => string.Equals(u.Upn, account.UserName, StringComparison.OrdinalIgnoreCase));
                if (user is null || user.Password != account.Password)
                {
                    throw new LdapOperationException(LdapFailure.InvalidCredentials, 49, user is null ? "525" : "52e");
                }

                if (user.Locked)
                {
                    throw new LdapOperationException(LdapFailure.AccountLocked, 49, "775");
                }

                if (user.Disabled)
                {
                    throw new LdapOperationException(LdapFailure.AccountDisabled, 49, "533");
                }
            }
        }

        return ValueTask.FromResult<ILdapConnection>(new Connection(this));
    }

    private bool Matches(FakeUser user, LdapFilter filter) => filter switch
    {
        LdapFilter.AndFilter and => and.Filters.All(f => Matches(user, f)),
        LdapFilter.EqualFilter { Attribute: "objectCategory", Value: "person" } => true,
        LdapFilter.EqualFilter { Attribute: "objectClass", Value: "user" } => true,
        LdapFilter.EqualFilter { Attribute: "userPrincipalName" } upn => string.Equals(user.Upn, upn.Value, StringComparison.OrdinalIgnoreCase),
        LdapFilter.EqualBytesFilter { Attribute: "objectGUID" } guid => guid.Value.AsSpan().SequenceEqual(user.ObjectGuid.ToByteArray()),
        LdapFilter.EqualBytesFilter { Attribute: "objectSid" } sid =>
            SecurityIdentifiers.TryParse(user.Sid) is { } bytes && SameBytes(bytes, sid.Value),
        LdapFilter.InChainFilter { Attribute: "memberOf" } chain => IsMember(user, chain.DistinguishedName),
        LdapFilter.RawFilter raw => RawFilter?.Invoke(user, raw.Filter) ?? true,
        _ => false,
    };

    private static bool SameBytes(byte[] a, ImmutableArray<byte> b) => a.AsSpan().SequenceEqual(b.AsSpan());

    private bool IsMember(FakeUser user, string groupDn)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(user.MemberOf);
        while (pending.Count > 0)
        {
            string group = pending.Pop();
            if (!seen.Add(group))
            {
                continue;
            }

            if (string.Equals(group, groupDn, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            foreach (string parent in GroupParents.GetValueOrDefault(group) ?? [])
            {
                pending.Push(parent);
            }
        }

        return false;
    }

    private static LdapEntry Entry(FakeUser user, ImmutableArray<string> attributes, bool globalCatalog)
    {
        var all = new Dictionary<string, IReadOnlyList<byte[]>>(StringComparer.OrdinalIgnoreCase)
        {
            ["objectGUID"] = [user.ObjectGuid.ToByteArray()],
            ["displayName"] = [Encoding.UTF8.GetBytes(user.DisplayName)],
            ["userAccountControl"] = [Encoding.UTF8.GetBytes(user.Disabled ? "514" : "512")],
        };
        if (!globalCatalog)
        {
            all["accountExpires"] = [Encoding.UTF8.GetBytes(user.AccountExpires.ToString(CultureInfo.InvariantCulture))];
        }

        if (user.Upn is not null)
        {
            all["userPrincipalName"] = [Encoding.UTF8.GetBytes(user.Upn)];
        }

        if (SecurityIdentifiers.TryParse(user.Sid) is { } sid)
        {
            all["objectSid"] = [sid];
        }

        var selected = all.Where(pair => attributes.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        return new LdapEntry("CN=" + user.ObjectGuid.ToString("N") + ",OU=Users,DC=corp,DC=example", selected);
    }

    private sealed class Connection(FakeDirectory directory) : ILdapConnection
    {
        public async ValueTask<LdapPage> SearchPageAsync(LdapSearch search, ImmutableArray<byte>? cookie, CancellationToken cancellationToken)
        {
            lock (directory.Searches)
            {
                directory.Searches.Add(search);
                if (directory.FailAfterPages is { } limit && directory.PagesServed >= limit)
                {
                    throw new LdapOperationException(LdapFailure.Unavailable, 81, null);
                }

                directory.PagesServed++;
            }

            int offset = cookie is { IsDefaultOrEmpty: false } c ? BinaryPrimitives.ReadInt32LittleEndian(c.AsSpan()) : 0;
            var matching = directory.Users.Where(u => directory.Matches(u, search.Filter)).ToList();
            var page = matching.Skip(offset).Take(search.PageSize).Select(u => Entry(u, search.Attributes, directory.GlobalCatalog)).ToList();
            int next = offset + page.Count;
            ImmutableArray<byte>? nextCookie = null;
            if (next < matching.Count)
            {
                byte[] bytes = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(bytes, next);
                nextCookie = [.. bytes];
            }

            if (nextCookie is null && directory.AfterLastPage is { } after)
            {
                directory.AfterLastPage = null;
                await after();
            }

            return new LdapPage(page, nextCookie);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Records revocations instead of writing sessions.</summary>
internal sealed class RecordingRevoker : ISessionRevoker
{
    public List<(Guid UserId, SessionRevocationReason Reason)> UserRevocations { get; } = [];

    public ValueTask<bool> RevokeSessionAsync(Guid sessionId, SessionRevocationReason reason, CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);

    public ValueTask<int> RevokeUserSessionsAsync(Guid userId, SessionRevocationReason reason, CancellationToken cancellationToken)
    {
        lock (UserRevocations)
        {
            UserRevocations.Add((userId, reason));
        }

        return ValueTask.FromResult(1);
    }
}

/// <summary>A reversible stand-in for the key ring: enough to show the clear password never reaches SQL.</summary>
internal sealed class ReversingSecretProtector : ISecretProtector
{
    public ValueTask<string> ProtectAsync(string secret, CancellationToken cancellationToken) =>
        ValueTask.FromResult("dp1:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(new string(secret.Reverse().ToArray()))));

    public ValueTask<string> UnprotectAsync(string protectedSecret, CancellationToken cancellationToken) =>
        ValueTask.FromResult(new string(Encoding.UTF8.GetString(Convert.FromBase64String(protectedSecret["dp1:".Length..])).Reverse().ToArray()));
}
