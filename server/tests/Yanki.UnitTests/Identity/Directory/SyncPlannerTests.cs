using System.Text;
using Yanki.Core.Domain;
using Yanki.Identity.Directory;
using Yanki.Identity.Directory.Ldap;

namespace Yanki.UnitTests.Identity.Directory;

/// <summary>The pure rules of the sync: objectGUID key, K8 login names and collisions, disabling, K9.</summary>
public sealed class SyncPlannerTests
{
    private static readonly DirectoryOptions Options = new();

    [Fact]
    public void New_accounts_are_created_with_the_lower_cased_upn_and_disabled_ones_are_not()
    {
        DirectoryAccount alice = Account("Alice.Smith@Corp.Example");
        DirectoryAccount off = Account("off@corp.example", disabled: true);

        SyncPlan plan = Plan([], [], [alice, off], admins: [alice.ObjectGuid]);

        UserWrite insert = Assert.Single(plan.Inserts);
        Assert.Equal("alice.smith@corp.example", insert.UserName);
        Assert.Equal("Alice.Smith@Corp.Example", insert.Upn);
        Assert.Equal(alice.ExternalId, insert.ExternalId);
        Assert.True(insert.IsOrgAdmin);
        Assert.Equal(1, plan.SkippedDisabled);
        Assert.Empty(plan.Errors);
    }

    [Fact]
    public void A_upn_longer_than_the_column_is_reported_not_truncated()
    {
        DirectoryAccount longOne = Account(new string('a', 120) + "@corp.example");
        StoredUser existing = Stored(Account("short@corp.example") with { ObjectGuid = Guid.NewGuid() });
        DirectoryAccount renamedTooLong = Account(new string('b', 129) + "@x") with { ObjectGuid = Guid.Parse(existing.ExternalId!) };

        SyncPlan plan = Plan([existing], [], [longOne, renamedTooLong]);

        Assert.Empty(plan.Inserts);
        Assert.Equal([SyncErrorKind.UpnTooLong, SyncErrorKind.UpnTooLong], plan.Errors.Select(e => e.Kind));

        // The existing user keeps its old name; nothing is ever cut to 128 characters.
        Assert.All(plan.Updates, u => Assert.Equal("short@corp.example", u.UserName));
        Assert.DoesNotContain(plan.Final.Values, w => w.UserName.Length == SyncPlanner.UserNameMaxLength);
    }

    [Fact]
    public void A_name_held_elsewhere_is_a_collision_and_never_merged()
    {
        var holder = new TakenIdentity(Guid.NewGuid(), "same@corp.example", null);
        DirectoryAccount twin = Account("SAME@corp.example");

        SyncPlan plan = Plan([], [holder], [twin]);

        Assert.Empty(plan.Inserts);
        SyncError error = Assert.Single(plan.Errors);
        Assert.Equal(new SyncError(SyncErrorKind.NameCollision, twin.ObjectGuid, holder.UserId), error);
    }

    [Fact]
    public void Two_objects_with_one_name_both_lose_unless_one_already_has_it()
    {
        DirectoryAccount first = Account("dup@corp.example");
        DirectoryAccount second = Account("dup@corp.example");

        SyncPlan fresh = Plan([], [], [first, second]);
        Assert.Empty(fresh.Inserts);
        Assert.Equal(2, fresh.Errors.Count);

        StoredUser owner = Stored(first);
        SyncPlan existing = Plan([owner], [], [first, second]);
        Assert.Empty(existing.Inserts);
        Assert.Equal(new SyncError(SyncErrorKind.NameCollision, second.ObjectGuid, owner.Id), Assert.Single(existing.Errors));
        Assert.Equal("dup@corp.example", existing.Final[first.ObjectGuid].UserName);
    }

    [Fact]
    public void A_rename_keeps_the_row_and_a_blocked_rename_frees_nothing()
    {
        DirectoryAccount a = Account("a@corp.example");
        DirectoryAccount c = Account("c@corp.example");
        StoredUser rowA = Stored(a);
        var elsewhere = new TakenIdentity(Guid.NewGuid(), "b@corp.example", null);

        // A wants b (held elsewhere) and keeps a; a new object wanting a must then lose too.
        SyncPlan plan = Plan([rowA], [elsewhere], [a with { Upn = "b@corp.example" }, c with { Upn = "a@corp.example" }]);

        Assert.Equal("a@corp.example", plan.Final[a.ObjectGuid].UserName);
        Assert.Empty(plan.Inserts);
        Assert.Equal([SyncErrorKind.NameCollision, SyncErrorKind.NameCollision], plan.Errors.Select(e => e.Kind));

        SyncPlan rename = Plan([rowA], [], [a with { Upn = "renamed@corp.example" }]);
        UserWrite update = Assert.Single(rename.Updates);
        Assert.Equal(rowA.Id, update.Id);
        Assert.Equal("renamed@corp.example", update.UserName);
    }

    [Fact]
    public void A_stale_row_of_the_same_source_still_holds_its_name()
    {
        StoredUser gone = Stored(Account("reused@corp.example"));
        DirectoryAccount recreated = Account("reused@corp.example");

        SyncPlan plan = Plan([gone], [], [recreated]);

        Assert.Empty(plan.Inserts);
        Assert.Equal(new SyncError(SyncErrorKind.NameCollision, recreated.ObjectGuid, gone.Id), plan.Errors[0]);
    }

    [Fact]
    public void A_sid_held_by_another_user_is_a_collision()
    {
        DirectoryAccount account = Account("sid@corp.example");
        var holder = new TakenIdentity(Guid.NewGuid(), null, account.Sid);

        SyncPlan plan = Plan([], [holder], [account]);

        Assert.Empty(plan.Inserts);
        Assert.Equal(SyncErrorKind.SidCollision, Assert.Single(plan.Errors).Kind);
    }

    [Fact]
    public void Disabled_and_vanished_users_are_disabled_deleted_rows_are_left_alone()
    {
        DirectoryAccount stays = Account("stays@corp.example");
        DirectoryAccount disabled = Account("disabled@corp.example");
        StoredUser vanished = Stored(Account("vanished@corp.example"));
        StoredUser deleted = Stored(Account("deleted@corp.example")) with { State = UserState.Deleted };

        SyncPlan plan = Plan(
            [Stored(stays), Stored(disabled), vanished, deleted],
            [],
            [stays, disabled with { Disabled = true }]);

        Assert.Equal(2, plan.Disabled);
        Assert.Equal(1, plan.Vanished);
        Assert.Equal(1, plan.Unchanged);
        Assert.Equal(UserState.Disabled, plan.Updates.Single(u => u.Id == vanished.Id).State);
        Assert.DoesNotContain(plan.Updates, u => u.Id == deleted.Id);
    }

    [Fact]
    public void The_vanish_guard_disables_nobody_when_too_many_disappear_at_once()
    {
        var options = new DirectoryOptions { MaxVanishedPercent = 25, VanishGuardMinimumUsers = 4 };
        List<StoredUser> users = [.. Enumerable.Range(0, 4).Select(i => Stored(Account($"u{i}@corp.example")))];

        SyncPlan plan = SyncPlanner.Plan(users, [], [], new HashSet<Guid>(), fullSync: true, options, Guid.NewGuid);

        Assert.Empty(plan.Updates);
        Assert.Equal(SyncErrorKind.VanishGuard, Assert.Single(plan.Errors).Kind);
    }

    [Fact]
    public void A_refresh_never_disables_rows_it_did_not_read()
    {
        StoredUser other = Stored(Account("other@corp.example"));
        DirectoryAccount me = Account("me@corp.example");

        SyncPlan plan = SyncPlanner.Plan([other], [], [me], new HashSet<Guid>(), fullSync: false, Options, Guid.NewGuid);

        Assert.Single(plan.Inserts);
        Assert.Empty(plan.Updates);
    }

    [Fact]
    public void Rows_written_after_the_read_began_are_neither_vanished_nor_overwritten()
    {
        var readStarted = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        DirectoryAccount reenabled = Account("back@corp.example");
        StoredUser refreshedBack = Stored(reenabled) with { UpdatedAt = readStarted.AddSeconds(1) };
        StoredUser provisioned = Stored(Account("new@corp.example")) with { UpdatedAt = readStarted.AddSeconds(2) };
        StoredUser old = Stored(Account("old@corp.example")) with { UpdatedAt = readStarted.AddDays(-1) };
        DirectoryAccount wantsNewName = Account("new@corp.example");

        // The read is older than both refreshed rows: it saw "back" disabled and did not see "new" at all.
        SyncPlan plan = SyncPlanner.Plan(
            [refreshedBack, provisioned, old], [], [reenabled with { Disabled = true }, wantsNewName], new HashSet<Guid>(),
            fullSync: true, Options, Guid.NewGuid, readStartedAt: readStarted);

        UserWrite only = Assert.Single(plan.Updates);
        Assert.Equal(old.Id, only.Id); // only the old row vanished
        Assert.Equal(1, plan.Vanished);
        Assert.Empty(plan.Inserts);    // the refreshed row still holds its name
        Assert.Equal(new SyncError(SyncErrorKind.NameCollision, wantsNewName.ObjectGuid, provisioned.Id), Assert.Single(plan.Errors));
    }

    [Fact]
    public void Names_are_compared_the_way_the_unique_index_compares_them()
    {
        var holder = new TakenIdentity(Guid.NewGuid(), "Alice@Corp.Example", null);
        DirectoryAccount alice = Account("alice@corp.example");

        SyncPlan ordinal = SyncPlanner.Plan([], [holder], [alice], new HashSet<Guid>(), fullSync: true, Options, Guid.NewGuid);
        SyncPlan collated = SyncPlanner.Plan([], [holder], [alice], new HashSet<Guid>(), fullSync: true, Options, Guid.NewGuid, StringComparer.OrdinalIgnoreCase);

        Assert.Single(ordinal.Inserts); // what would hit UQ(home_domain, user_name)
        Assert.Empty(collated.Inserts);
        Assert.Equal(new SyncError(SyncErrorKind.NameCollision, alice.ObjectGuid, holder.UserId), Assert.Single(collated.Errors));
    }

    [Fact]
    public void Admin_membership_is_recomputed_and_informational_fields_are_clipped()
    {
        DirectoryAccount admin = Account("boss@corp.example") with { DisplayName = new string('d', 300), Email = new string('e', 400) };
        StoredUser row = Stored(admin with { DisplayName = "Boss" }) with { IsOrgAdmin = true };

        SyncPlan plan = Plan([row], [], [admin]);

        UserWrite update = Assert.Single(plan.Updates);
        Assert.False(update.IsOrgAdmin);
        Assert.Equal(256, update.DisplayName.Length);
        Assert.Null(update.Email);
    }

    [Fact]
    public void An_entry_is_decoded_from_raw_attributes()
    {
        var guid = Guid.NewGuid();
        byte[] sid = SecurityIdentifiers.TryParse("S-1-5-21-1004336348-1177238915-682003330-512")!;
        var entry = new LdapEntry("CN=x", new Dictionary<string, IReadOnlyList<byte[]>>(StringComparer.OrdinalIgnoreCase)
        {
            ["objectGUID"] = [guid.ToByteArray()],
            ["objectSid"] = [sid],
            ["userPrincipalName"] = [Encoding.UTF8.GetBytes("x@corp.example")],
            ["givenName"] = [Encoding.UTF8.GetBytes("Ada")],
            ["sn"] = [Encoding.UTF8.GetBytes("Lovelace")],
            ["userAccountControl"] = [Encoding.UTF8.GetBytes("514")],
        });

        DirectoryAccount account = DirectoryAccount.FromEntry(entry, DateTimeOffset.UnixEpoch)!;

        Assert.Equal(guid, account.ObjectGuid);
        Assert.Equal("S-1-5-21-1004336348-1177238915-682003330-512", account.Sid);
        Assert.Equal("Ada Lovelace", account.DisplayName);
        Assert.True(account.Disabled);
        Assert.Null(DirectoryAccount.FromEntry(new LdapEntry("CN=y", new Dictionary<string, IReadOnlyList<byte[]>>()), DateTimeOffset.UnixEpoch));
        Assert.Null(SecurityIdentifiers.TryParse("S-1-5-21-x"));
        Assert.Null(SecurityIdentifiers.TryFormat([1, 5, 0]));
    }

    [Theory]
    [InlineData("0", false)]                   // never
    [InlineData("9223372036854775807", false)] // never (a new account)
    [InlineData(null, false)]                  // not returned (a global catalog)
    [InlineData("134115264000000000", true)]   // exactly now: 2025-12-30T00:00:00Z
    [InlineData("134115263999999999", true)]
    [InlineData("134115264000000001", false)]
    [InlineData("1", true)]
    [InlineData("2650467744000000000", false)] // the year 10000: beyond DateTimeOffset
    [InlineData("9223372036854775806", false)]
    public void An_account_is_disabled_from_its_expiry_date_on(string? accountExpires, bool disabled)
    {
        DateTimeOffset now = new(2025, 12, 30, 0, 0, 0, TimeSpan.Zero);
        var attributes = new Dictionary<string, IReadOnlyList<byte[]>>(StringComparer.OrdinalIgnoreCase)
        {
            ["objectGUID"] = [Guid.NewGuid().ToByteArray()],
            ["userAccountControl"] = [Encoding.UTF8.GetBytes("512")],
        };
        if (accountExpires is not null)
        {
            attributes["accountExpires"] = [Encoding.UTF8.GetBytes(accountExpires)];
        }

        Assert.Equal(disabled, DirectoryAccount.FromEntry(new LdapEntry("CN=x", attributes), now)!.Disabled);
    }

    private static SyncPlan Plan(IReadOnlyCollection<StoredUser> users, IReadOnlyCollection<TakenIdentity> elsewhere, IReadOnlyCollection<DirectoryAccount> accounts, HashSet<Guid>? admins = null) =>
        SyncPlanner.Plan(users, elsewhere, accounts, admins ?? [], fullSync: true, Options, Guid.NewGuid);

    private static int _sid = 2000;

    private static DirectoryAccount Account(string upn, bool disabled = false) =>
        new(Guid.NewGuid(), $"S-1-5-21-1-2-3-{Interlocked.Increment(ref _sid)}", upn, "Name", null, null, null, disabled);

    private static StoredUser Stored(DirectoryAccount account) =>
        new(Guid.NewGuid(), account.ExternalId, SyncPlanner.LoginName(account.Upn!), account.Sid, account.Upn, account.DisplayName,
            account.Email, account.Title, account.Department, account.Disabled ? UserState.Disabled : UserState.Active, IsOrgAdmin: false);
}
