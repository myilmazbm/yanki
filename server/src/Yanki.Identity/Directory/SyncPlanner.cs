using System.Globalization;
using Yanki.Core.Domain;

namespace Yanki.Identity.Directory;

/// <summary>A <c>users</c> row of a directory source, as the planner needs it.</summary>
internal sealed record StoredUser(
    Guid Id,
    string? ExternalId,
    string UserName,
    string? Sid,
    string? Upn,
    string DisplayName,
    string? Email,
    string? Title,
    string? Department,
    UserState State,
    bool IsOrgAdmin,
    bool IsOrgAdminGranted = false,
    DateTime UpdatedAt = default)
{
    /// <summary>Prints the id and state only.</summary>
    public override string ToString() => $"StoredUser {{ Id = {Id}, State = {State} }}";
}

/// <summary>A login name or SID already held by a user of another source (or a local user) in the same home domain.</summary>
/// <param name="UserId">The holder.</param>
/// <param name="UserName">Its user name when it is in the same home domain, otherwise null.</param>
/// <param name="Sid">Its SID, if any (SIDs are unique across every source).</param>
internal sealed record TakenIdentity(Guid UserId, string? UserName, string? Sid)
{
    public override string ToString() => $"TakenIdentity {{ UserId = {UserId} }}";
}

/// <summary>A row the plan inserts or updates (the full new state of the row).</summary>
internal sealed record UserWrite(
    Guid Id,
    string ExternalId,
    string UserName,
    string? Sid,
    string? Upn,
    string DisplayName,
    string? Email,
    string? Title,
    string? Department,
    UserState State,
    bool IsOrgAdmin)
{
    public override string ToString() => $"UserWrite {{ Id = {Id}, State = {State}, IsOrgAdmin = {IsOrgAdmin} }}";
}

/// <summary>Why an account was not provisioned (or not renamed) by a sync; reported to the administrator.</summary>
internal enum SyncErrorKind
{
    /// <summary>The account has no userPrincipalName, so it has no login name (K8).</summary>
    MissingUpn,

    /// <summary>The lower-cased UPN is longer than the 128 characters of <c>users.user_name</c>; never truncated (K8).</summary>
    UpnTooLong,

    /// <summary>The lower-cased UPN is already the login name of another user; never merged (K8).</summary>
    NameCollision,

    /// <summary>The SID already belongs to another user.</summary>
    SidCollision,

    /// <summary>Too many active users vanished at once; none of them was disabled (<see cref="DirectoryOptions.MaxVanishedPercent"/>).</summary>
    VanishGuard,
}

/// <summary>One reported problem. Carries ids only, no personal data.</summary>
/// <param name="Kind">What went wrong.</param>
/// <param name="ObjectGuid">The directory object, when the error is about one.</param>
/// <param name="ConflictingUserId">The Yanki user that already holds the name or SID, when known.</param>
internal sealed record SyncError(SyncErrorKind Kind, Guid? ObjectGuid, Guid? ConflictingUserId);

/// <summary>What a sync (or a single-user refresh) changes.</summary>
internal sealed class SyncPlan
{
    public List<UserWrite> Inserts { get; } = [];

    public List<UserWrite> Updates { get; } = [];

    public List<SyncError> Errors { get; } = [];

    /// <summary>The resulting row of every account that has one after the plan is applied, by objectGUID.</summary>
    public Dictionary<Guid, UserWrite> Final { get; } = [];

    public int Seen { get; set; }

    public int Unchanged { get; set; }

    /// <summary>Active users the plan disables (disabled in the directory, or vanished from it).</summary>
    public int Disabled { get; set; }

    /// <summary>Of <see cref="Disabled"/>, those that vanished from the directory.</summary>
    public int Vanished { get; set; }

    public int Reenabled { get; set; }

    /// <summary>Disabled directory accounts that have no Yanki user and are not created.</summary>
    public int SkippedDisabled { get; set; }
}

/// <summary>
/// Computes what a directory read means for the <c>users</c> table: the pure heart of the sync, tested
/// without SQL or LDAP. Rules (docs/identity-directory.md):
/// <list type="bullet">
/// <item>The key is objectGUID (<c>external_id</c>); a renamed or moved object, or a changed UPN, is the same user.</item>
/// <item>The login name is the lower-cased UPN (K8). Longer than 128 characters, or already held by another
/// user (another source, a local user, a stale row of this source, or a second object with the same UPN),
/// it is reported and the account is not provisioned, or an existing user keeps its old name. Never truncated, never merged.</item>
/// <item>A user disabled in the directory, or gone from it, becomes <see cref="UserState.Disabled"/>; re-enabled, it becomes
/// active again. <see cref="UserState.Deleted"/> rows are never touched.</item>
/// <item><c>is_org_admin</c> is membership of the admin group, nested groups included (K9).</item>
/// </list>
/// </summary>
internal static class SyncPlanner
{
    internal const int UserNameMaxLength = 128;
    private const int DisplayNameMaxLength = 256;
    private const int EmailMaxLength = 320;
    private const int TitleMaxLength = 128;
    private const int DepartmentMaxLength = 128;
    private const int UpnMaxLength = 1024;

    /// <summary>The login name of a UPN (K8): lower-cased with the invariant culture.</summary>
    public static string LoginName(string upn) => upn.ToLowerInvariant();

    /// <summary>Plans a sync.</summary>
    /// <param name="sourceUsers">Rows of the source. In a full sync, all of them; in a refresh, those that hold the account's key, name or SID.</param>
    /// <param name="elsewhere">Names and SIDs held by users of other sources.</param>
    /// <param name="accounts">What the directory returned.</param>
    /// <param name="admins">objectGUIDs of the admin group's (nested) members.</param>
    /// <param name="fullSync">True for a sync, where rows the directory did not return have vanished; false for a single-user refresh.</param>
    /// <param name="options">Guard settings.</param>
    /// <param name="newId">Id generator for inserted rows.</param>
    /// <param name="nameComparer">
    /// Equality of login names as the unique index <c>UQ(home_domain, user_name)</c> sees it (the column's collation,
    /// which ignores case and width); ordinal when null.
    /// </param>
    /// <param name="readStartedAt">
    /// Full sync only: when the directory read began. A row written after that (a sign-in refresh during the read)
    /// is newer than the read: it is neither counted as vanished nor overwritten, and keeps its name and SID.
    /// </param>
    public static SyncPlan Plan(
        IReadOnlyCollection<StoredUser> sourceUsers,
        IReadOnlyCollection<TakenIdentity> elsewhere,
        IReadOnlyCollection<DirectoryAccount> accounts,
        IReadOnlySet<Guid> admins,
        bool fullSync,
        DirectoryOptions options,
        Func<Guid> newId,
        IEqualityComparer<string>? nameComparer = null,
        DateTime? readStartedAt = null)
    {
        ArgumentNullException.ThrowIfNull(sourceUsers);
        ArgumentNullException.ThrowIfNull(elsewhere);
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(admins);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(newId);
        IEqualityComparer<string> names = nameComparer ?? StringComparer.Ordinal;
        bool NewerThanRead(StoredUser user) => fullSync && readStartedAt is { } started && user.UpdatedAt > started;

        var plan = new SyncPlan();
        var byGuid = new Dictionary<Guid, StoredUser>();
        foreach (StoredUser user in sourceUsers)
        {
            if (Guid.TryParse(user.ExternalId, CultureInfo.InvariantCulture, out Guid key))
            {
                byGuid.TryAdd(key, user);
            }
        }

        // 1. Candidates: one per directory object, with the name and SID it wants.
        var candidates = new List<Candidate>();
        var seenObjects = new HashSet<Guid>();
        var seenRows = new HashSet<Guid>();
        foreach (DirectoryAccount account in accounts)
        {
            if (!seenObjects.Add(account.ObjectGuid))
            {
                continue;
            }

            plan.Seen++;
            byGuid.TryGetValue(account.ObjectGuid, out StoredUser? existing);
            if (existing is not null)
            {
                seenRows.Add(existing.Id);
                if (existing.State == UserState.Deleted)
                {
                    continue;
                }

                if (NewerThanRead(existing))
                {
                    // Written after this read began: the read is older than the row and must not overwrite it.
                    plan.Unchanged++;
                    continue;
                }
            }

            var candidate = new Candidate(account, existing);
            string? name = account.Upn is null ? null : LoginName(account.Upn);
            if (name is null)
            {
                candidate.Reject(plan, SyncErrorKind.MissingUpn, null);
            }
            else if (name.Length > UserNameMaxLength)
            {
                candidate.Reject(plan, SyncErrorKind.UpnTooLong, null);
            }
            else
            {
                candidate.Name = name;
            }

            candidates.Add(candidate);
        }

        // 2. Names and SIDs that are held and will not move.
        var fixedNames = new Dictionary<string, Guid>(names);
        var fixedSids = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (TakenIdentity taken in elsewhere)
        {
            if (taken.UserName is not null)
            {
                fixedNames.TryAdd(taken.UserName, taken.UserId);
            }

            if (taken.Sid is not null)
            {
                fixedSids.TryAdd(taken.Sid, taken.UserId);
            }
        }

        foreach (StoredUser user in sourceUsers)
        {
            if (!seenRows.Contains(user.Id) || user.State == UserState.Deleted || NewerThanRead(user))
            {
                Hold(fixedNames, fixedSids, user);
            }
        }

        foreach (Candidate candidate in candidates.Where(static c => c.Rejected && c.Existing is not null))
        {
            Hold(fixedNames, fixedSids, candidate.Existing!);
        }

        // 3. Resolve conflicts to a fixed point: a rejected existing user keeps its old name and SID,
        // which can in turn block another candidate.
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var group in candidates.Where(static c => !c.Rejected).GroupBy(static c => c.Name!, names).ToList())
            {
                changed |= ResolveGroup(plan, [.. group], fixedNames, SyncErrorKind.NameCollision,
                    (c, value) => c.Existing is { } held && names.Equals(held.UserName, value), fixedNames, fixedSids);
            }

            foreach (var group in candidates.Where(static c => !c.Rejected && c.Account.Sid is not null)
                         .GroupBy(static c => c.Account.Sid!, StringComparer.OrdinalIgnoreCase).ToList())
            {
                changed |= ResolveGroup(plan, [.. group], fixedSids, SyncErrorKind.SidCollision,
                    static (c, value) => string.Equals(c.Existing?.Sid, value, StringComparison.OrdinalIgnoreCase), fixedNames, fixedSids);
            }
        }

        // 4. Writes.
        foreach (Candidate candidate in candidates)
        {
            DirectoryAccount account = candidate.Account;
            UserState state = account.Disabled ? UserState.Disabled : UserState.Active;
            bool isAdmin = admins.Contains(account.ObjectGuid);
            StoredUser? existing = candidate.Existing;

            if (existing is null)
            {
                if (candidate.Rejected)
                {
                    continue;
                }

                if (account.Disabled)
                {
                    plan.SkippedDisabled++;
                    continue;
                }

                UserWrite insert = Write(newId(), account, candidate.Name!, account.Sid, Clip(account.Upn, UpnMaxLength), state, isAdmin);
                plan.Inserts.Add(insert);
                plan.Final[account.ObjectGuid] = insert;
                continue;
            }

            UserWrite update = candidate.Rejected
                ? Write(existing.Id, account, existing.UserName, existing.Sid, existing.Upn, state, isAdmin)
                : Write(existing.Id, account, candidate.Name!, account.Sid, Clip(account.Upn, UpnMaxLength), state, isAdmin);
            plan.Final[account.ObjectGuid] = update;
            CountTransition(plan, existing.State, state);
            if (SameAs(update, existing))
            {
                plan.Unchanged++;
            }
            else
            {
                plan.Updates.Add(update);
            }
        }

        // 5. Vanished users (full sync only).
        if (fullSync)
        {
            // A row without an external id was not written by the sync and is never matched; it is left alone.
            // Nor is a row written after the read began (a refresh provisioned or re-enabled it meanwhile).
            var vanished = sourceUsers.Where(u => u.State == UserState.Active && u.ExternalId is not null && !seenRows.Contains(u.Id) && !NewerThanRead(u)).ToList();
            int active = sourceUsers.Count(static u => u.State == UserState.Active);
            if (vanished.Count > 0 && active >= options.VanishGuardMinimumUsers &&
                vanished.Count * 100L > active * (long)options.MaxVanishedPercent)
            {
                plan.Errors.Add(new SyncError(SyncErrorKind.VanishGuard, null, null));
            }
            else
            {
                foreach (StoredUser user in vanished)
                {
                    plan.Updates.Add(new UserWrite(
                        user.Id, user.ExternalId!, user.UserName, user.Sid, user.Upn, user.DisplayName,
                        user.Email, user.Title, user.Department, UserState.Disabled, IsOrgAdmin: false));
                    plan.Disabled++;
                    plan.Vanished++;
                }
            }
        }

        return plan;
    }

    private static bool ResolveGroup(
        SyncPlan plan,
        List<Candidate> group,
        Dictionary<string, Guid> fixedValues,
        SyncErrorKind kind,
        Func<Candidate, string, bool> alreadyHolds,
        Dictionary<string, Guid> fixedNames,
        Dictionary<string, Guid> fixedSids)
    {
        string value = kind == SyncErrorKind.NameCollision ? group[0].Name! : group[0].Account.Sid!;
        bool changed = false;
        if (fixedValues.TryGetValue(value, out Guid holder))
        {
            foreach (Candidate candidate in group.Where(c => c.Existing?.Id != holder))
            {
                changed |= RejectAndHold(plan, candidate, kind, holder, fixedNames, fixedSids);
            }

            return changed;
        }

        if (group.Count == 1)
        {
            return false;
        }

        // Two objects want the same name or SID: the one that already has it keeps it, none wins otherwise.
        Candidate? keeper = group.FirstOrDefault(c => alreadyHolds(c, value));
        foreach (Candidate candidate in group.Where(c => !ReferenceEquals(c, keeper)))
        {
            changed |= RejectAndHold(plan, candidate, kind, keeper?.Existing?.Id, fixedNames, fixedSids);
        }

        return changed;
    }

    private static bool RejectAndHold(
        SyncPlan plan,
        Candidate candidate,
        SyncErrorKind kind,
        Guid? holder,
        Dictionary<string, Guid> fixedNames,
        Dictionary<string, Guid> fixedSids)
    {
        candidate.Reject(plan, kind, holder);
        if (candidate.Existing is null)
        {
            return false;
        }

        Hold(fixedNames, fixedSids, candidate.Existing);
        return true;
    }

    private static void Hold(Dictionary<string, Guid> names, Dictionary<string, Guid> sids, StoredUser user)
    {
        names.TryAdd(user.UserName, user.Id);
        if (user.Sid is not null)
        {
            sids.TryAdd(user.Sid, user.Id);
        }
    }

    private static void CountTransition(SyncPlan plan, UserState before, UserState after)
    {
        if (before == UserState.Active && after == UserState.Disabled)
        {
            plan.Disabled++;
        }
        else if (before == UserState.Disabled && after == UserState.Active)
        {
            plan.Reenabled++;
        }
    }

    private static UserWrite Write(Guid id, DirectoryAccount account, string userName, string? sid, string? upn, UserState state, bool isAdmin) =>
        new(
            id,
            account.ExternalId,
            userName,
            sid,
            upn,
            Clip(account.DisplayName, DisplayNameMaxLength) is { Length: > 0 } display ? display : userName,
            account.Email is { Length: <= EmailMaxLength } email ? email : null,
            Clip(account.Title, TitleMaxLength),
            Clip(account.Department, DepartmentMaxLength),
            state,
            isAdmin);

    private static bool SameAs(UserWrite write, StoredUser user) =>
        string.Equals(write.ExternalId, user.ExternalId, StringComparison.Ordinal) &&
        string.Equals(write.UserName, user.UserName, StringComparison.Ordinal) &&
        string.Equals(write.Sid, user.Sid, StringComparison.Ordinal) &&
        string.Equals(write.Upn, user.Upn, StringComparison.Ordinal) &&
        string.Equals(write.DisplayName, user.DisplayName, StringComparison.Ordinal) &&
        string.Equals(write.Email, user.Email, StringComparison.Ordinal) &&
        string.Equals(write.Title, user.Title, StringComparison.Ordinal) &&
        string.Equals(write.Department, user.Department, StringComparison.Ordinal) &&
        write.State == user.State &&
        write.IsOrgAdmin == user.IsOrgAdmin;

    /// <summary>Informational fields are clipped to their column; the login name never is.</summary>
    private static string? Clip(string? value, int max) => value is null || value.Length <= max ? value : value[..max];

    private sealed class Candidate(DirectoryAccount account, StoredUser? existing)
    {
        public DirectoryAccount Account { get; } = account;

        public StoredUser? Existing { get; } = existing;

        public string? Name { get; set; }

        public bool Rejected { get; private set; }

        public void Reject(SyncPlan plan, SyncErrorKind kind, Guid? holder)
        {
            if (Rejected)
            {
                return;
            }

            Rejected = true;
            plan.Errors.Add(new SyncError(kind, Account.ObjectGuid, holder));
        }
    }
}
