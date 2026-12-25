using System.Text.Json;
using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;
using Yanki.Identity.Directory;
using Yanki.Identity.Directory.Ldap;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.Directory;

/// <summary>
/// The full sync against the fake directory and LocalDB: paging, renames, UPN changes, deletion,
/// disabled accounts, nested admin groups, K8 collisions and over-long names, idempotency, the leader
/// lock, and that a directory failure changes nothing.
/// </summary>
public sealed class DirectorySyncTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private const string AdminGroup = "CN=Yanki Admins,OU=Groups,DC=corp,DC=example";
    private const string NestedGroup = "CN=Helpdesk Leads,OU=Groups,DC=corp,DC=example";

    private static readonly CancellationToken Ct = CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task Paged_sync_creates_users_keyed_by_object_guid_and_a_second_run_changes_nothing()
    {
        await using var harness = new DirectoryHarness(fixture, new Dictionary<string, string?> { ["Yanki:Identity:Directory:PageSize"] = "2" });
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        var people = Enumerable.Range(0, 5).Select(i => harness.Directory.Add($"User{i}@{suffix.ToUpperInvariant()}")).ToList();

        Assert.Equal(SyncRunOutcome.Completed, await harness.Syncer.RunAsync(source, Ct));

        Assert.True(harness.Directory.PagesServed >= 3, "five users with a page size of two take three pages");
        Dictionary<string, DbUser> users = await harness.UsersAsync(source);
        Assert.Equal(5, users.Count);
        FakeUser first = people[0];
        DbUser row = users[DirectoryAccount.FormatExternalId(first.ObjectGuid)];
        Assert.Equal($"user0@{suffix}", row.UserName); // K8: lower-cased UPN
        Assert.Equal(first.Upn, row.Upn);              // spelling preserved
        Assert.Equal(first.Sid, row.Sid);
        Assert.Equal(UserState.Active, row.State);

        // Idempotent: nothing is rewritten.
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(SyncRunOutcome.Completed, await harness.Syncer.RunAsync(source, Ct));
        Dictionary<string, DbUser> again = await harness.UsersAsync(source);
        Assert.All(users, pair => Assert.Equal(pair.Value, again[pair.Key]));
        using JsonDocument report = JsonDocument.Parse((await harness.LatestReportAsync(source))!);
        Assert.Equal("succeeded", report.RootElement.GetProperty("status").GetString());
        Assert.Equal(5, report.RootElement.GetProperty("unchanged").GetInt32());
        Assert.Equal(0, report.RootElement.GetProperty("updated").GetInt32());
    }

    [RequiresSqlServerFact]
    public async Task A_changed_upn_renames_the_same_user_and_two_users_can_swap_names()
    {
        await using var harness = new DirectoryHarness(fixture);
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        FakeUser a = harness.Directory.Add($"a@{suffix}");
        FakeUser b = harness.Directory.Add($"b@{suffix}");
        await harness.Syncer.RunAsync(source, Ct);
        Dictionary<string, DbUser> before = await harness.UsersAsync(source);

        // Renamed in AD (same objectGUID) and, separately, the two names swapped in one run.
        a.Upn = $"b@{suffix}";
        b.Upn = $"a@{suffix}";
        await harness.Syncer.RunAsync(source, Ct);

        Dictionary<string, DbUser> after = await harness.UsersAsync(source);
        DbUser rowA = after[DirectoryAccount.FormatExternalId(a.ObjectGuid)];
        Assert.Equal(before[DirectoryAccount.FormatExternalId(a.ObjectGuid)].Id, rowA.Id);
        Assert.Equal($"b@{suffix}", rowA.UserName);
        Assert.Equal($"a@{suffix}", after[DirectoryAccount.FormatExternalId(b.ObjectGuid)].UserName);
    }

    [RequiresSqlServerFact]
    public async Task Deleted_and_disabled_accounts_become_disabled_and_their_sessions_are_revoked()
    {
        await using var harness = new DirectoryHarness(fixture);
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        FakeUser leaver = harness.Directory.Add($"leaver@{suffix}");
        FakeUser suspended = harness.Directory.Add($"suspended@{suffix}");
        FakeUser stays = harness.Directory.Add($"stays@{suffix}");
        await harness.Syncer.RunAsync(source, Ct);
        Dictionary<string, DbUser> users = await harness.UsersAsync(source);
        Guid leaverId = users[DirectoryAccount.FormatExternalId(leaver.ObjectGuid)].Id;
        Guid suspendedId = users[DirectoryAccount.FormatExternalId(suspended.ObjectGuid)].Id;
        Guid staysId = users[DirectoryAccount.FormatExternalId(stays.ObjectGuid)].Id;
        await harness.AddSessionAsync(leaverId);
        await harness.AddSessionAsync(suspendedId);
        await harness.AddSessionAsync(staysId);

        harness.Directory.Users.Remove(leaver);
        suspended.Disabled = true;
        await harness.Syncer.RunAsync(source, Ct);

        users = await harness.UsersAsync(source);
        Assert.Equal(UserState.Disabled, users[DirectoryAccount.FormatExternalId(leaver.ObjectGuid)].State);
        Assert.Equal(UserState.Disabled, users[DirectoryAccount.FormatExternalId(suspended.ObjectGuid)].State);
        Assert.Equal(UserState.Active, users[DirectoryAccount.FormatExternalId(stays.ObjectGuid)].State);
        Assert.Equal(
            new[] { leaverId, suspendedId }.Order(),
            harness.Revoker.UserRevocations.Where(r => r.Reason == SessionRevocationReason.UserDisabled).Select(r => r.UserId).Order());

        // Enabled again in AD: active again.
        suspended.Disabled = false;
        await harness.Syncer.RunAsync(source, Ct);
        Assert.Equal(UserState.Active, (await harness.UsersAsync(source))[DirectoryAccount.FormatExternalId(suspended.ObjectGuid)].State);
    }

    [RequiresSqlServerFact]
    public async Task An_account_whose_expiry_date_passes_between_two_syncs_becomes_disabled_and_its_sessions_are_revoked()
    {
        await using var harness = new DirectoryHarness(fixture);
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        DateTimeOffset start = fixture.Clock.GetUtcNow();
        FakeUser guest = harness.Directory.Add($"guest@{suffix}");
        guest.AccountExpires = start.AddMinutes(10).ToFileTime();
        FakeUser later = harness.Directory.Add($"later@{suffix}");
        later.AccountExpires = start.AddDays(7).ToFileTime();
        FakeUser cleared = harness.Directory.Add($"cleared@{suffix}");
        cleared.AccountExpires = 0;
        FakeUser never = harness.Directory.Add($"never@{suffix}");
        await harness.Syncer.RunAsync(source, Ct);
        Dictionary<string, DbUser> users = await harness.UsersAsync(source);
        Assert.Equal(4, users.Count);
        Assert.All(users.Values, u => Assert.Equal(UserState.Active, u.State));
        foreach (DbUser user in users.Values)
        {
            await harness.AddSessionAsync(user.Id);
        }

        // Nothing changes in the directory: only the time passes.
        fixture.Clock.Advance(TimeSpan.FromMinutes(15));
        await harness.Syncer.RunAsync(source, Ct);

        users = await harness.UsersAsync(source);
        DbUser expired = users[DirectoryAccount.FormatExternalId(guest.ObjectGuid)];
        Assert.Equal(UserState.Disabled, expired.State);
        Assert.All(
            new[] { later, cleared, never },
            u => Assert.Equal(UserState.Active, users[DirectoryAccount.FormatExternalId(u.ObjectGuid)].State));
        Assert.Equal((expired.Id, SessionRevocationReason.UserDisabled), Assert.Single(harness.Revoker.UserRevocations));

        // The end date is moved: active again.
        guest.AccountExpires = fixture.Clock.GetUtcNow().AddDays(1).ToFileTime();
        await harness.Syncer.RunAsync(source, Ct);
        Assert.Equal(UserState.Active, (await harness.UsersAsync(source))[DirectoryAccount.FormatExternalId(guest.ObjectGuid)].State);
    }

    [Fact]
    public async Task A_read_without_expiry_dates_disables_nobody_and_counts_the_accounts()
    {
        var directory = new FakeDirectory { GlobalCatalog = true };
        directory.Add("guest@corp.example").AccountExpires = 1;
        directory.Add("off@corp.example", disabled: true);
        ActiveDirectorySourceConfig config = ActiveDirectorySourceConfig.Parse(DirectoryHarness.Config());
        await using ILdapConnection connection = await directory.ConnectAsync(
            LdapConnectionPlan.For(config, TimeSpan.FromSeconds(30)), LdapCredential.ServiceIdentity, Ct);

        (List<DirectoryAccount> accounts, int skipped, int withoutExpiry) =
            await DirectoryAccountReader.ReadAllUsersAsync(connection, config, 1, TimeProvider.System, Ct);

        Assert.Equal([false, true], accounts.Select(a => a.Disabled));
        Assert.Equal(0, skipped);
        Assert.Equal(2, withoutExpiry);
    }

    [RequiresSqlServerFact]
    public async Task Org_admin_follows_nested_membership_of_the_configured_group()
    {
        await using var harness = new DirectoryHarness(fixture);
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix, AdminGroup));
        harness.Directory.GroupParents[NestedGroup] = [AdminGroup];
        FakeUser direct = harness.Directory.Add($"direct@{suffix}", false, AdminGroup);
        FakeUser nested = harness.Directory.Add($"nested@{suffix}", false, NestedGroup);
        FakeUser plain = harness.Directory.Add($"plain@{suffix}");

        await harness.Syncer.RunAsync(source, Ct);

        Dictionary<string, DbUser> users = await harness.UsersAsync(source);
        Assert.True(users[DirectoryAccount.FormatExternalId(direct.ObjectGuid)].IsOrgAdmin);
        Assert.True(users[DirectoryAccount.FormatExternalId(nested.ObjectGuid)].IsOrgAdmin);
        Assert.False(users[DirectoryAccount.FormatExternalId(plain.ObjectGuid)].IsOrgAdmin);
        Assert.Contains(harness.Directory.Searches, s => s.Filter.ToString().Contains(":1.2.840.113556.1.4.1941:=", StringComparison.Ordinal));

        // Removed from the nested group: no longer admin after the next sync.
        nested.MemberOf.Clear();
        await harness.Syncer.RunAsync(source, Ct);
        Assert.False((await harness.UsersAsync(source))[DirectoryAccount.FormatExternalId(nested.ObjectGuid)].IsOrgAdmin);
    }

    [RequiresSqlServerFact]
    public async Task A_name_held_by_another_source_and_an_over_long_upn_are_reported_never_merged_or_truncated()
    {
        await using var harness = new DirectoryHarness(fixture);
        string suffix = DirectoryHarness.NewSuffix();
        Guid first = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        Guid second = await harness.CreateSourceAsync(DirectoryHarness.Config(DirectoryHarness.NewSuffix()));

        // The first source provisions the name.
        harness.Directory.Add($"same@{suffix}");
        await harness.Syncer.RunAsync(first, Ct);
        Guid holder = (await harness.UsersAsync(first)).Values.Single().Id;

        // The second "forest" has another object with the same UPN, and one whose UPN is too long.
        harness.Directory.Users.Clear();
        FakeUser twin = harness.Directory.Add($"SAME@{suffix}");
        FakeUser longName = harness.Directory.Add(new string('x', 120) + "@" + suffix);
        FakeUser fine = harness.Directory.Add($"fine@{suffix}");
        await harness.Syncer.RunAsync(second, Ct);

        Dictionary<string, DbUser> users = await harness.UsersAsync(second);
        Assert.Equal([DirectoryAccount.FormatExternalId(fine.ObjectGuid)], users.Keys);
        Assert.Equal(holder, (await harness.UsersAsync(first)).Values.Single().Id);

        using JsonDocument report = JsonDocument.Parse((await harness.LatestReportAsync(second))!);
        Assert.Equal("completed_with_errors", report.RootElement.GetProperty("status").GetString());
        var errors = report.RootElement.GetProperty("errors").EnumerateArray()
            .ToDictionary(e => e.GetProperty("objectGuid").GetString()!, e => e);
        Assert.Equal("name_collision", errors[DirectoryAccount.FormatExternalId(twin.ObjectGuid)].GetProperty("kind").GetString());
        Assert.Equal(holder, errors[DirectoryAccount.FormatExternalId(twin.ObjectGuid)].GetProperty("conflictingUserId").GetGuid());
        Assert.Equal("upn_too_long", errors[DirectoryAccount.FormatExternalId(longName.ObjectGuid)].GetProperty("kind").GetString());

        // The report names objects by id only: no UPN or display name.
        string raw = (await harness.LatestReportAsync(second))!;
        Assert.DoesNotContain(suffix, raw, StringComparison.OrdinalIgnoreCase);
    }

    [RequiresSqlServerFact]
    public async Task A_name_held_by_a_local_user_is_a_collision()
    {
        await using var harness = new DirectoryHarness(fixture);
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        Guid local = (await fixture.CreateUsersAsync(1, $"local@{suffix}", Ct))[0]; // user name "local@<suffix>0"
        FakeUser clash = harness.Directory.Add($"local@{suffix}0");

        await harness.Syncer.RunAsync(source, Ct);

        Assert.Empty(await harness.UsersAsync(source));
        using JsonDocument report = JsonDocument.Parse((await harness.LatestReportAsync(source))!);
        JsonElement error = report.RootElement.GetProperty("errors")[0];
        Assert.Equal(DirectoryAccount.FormatExternalId(clash.ObjectGuid), error.GetProperty("objectGuid").GetString());
        Assert.Equal(local, error.GetProperty("conflictingUserId").GetGuid());
    }

    [RequiresSqlServerFact]
    public async Task A_name_held_in_another_case_is_a_collision_in_the_sync_and_at_sign_in()
    {
        await using var harness = new DirectoryHarness(fixture);
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));

        // The unique index compares names with the column's case-insensitive collation.
        Guid local = (await fixture.CreateUsersAsync(1, "case-" + suffix, Ct))[0];
        await using (SqlConnection connection = await fixture.OpenAsync(Ct))
        await using (var rename = new SqlCommand("UPDATE users SET user_name = @name WHERE id = @id;", connection))
        {
            rename.Parameters.AddWithValue("@name", $"Local@{suffix.ToUpperInvariant()}");
            rename.Parameters.AddWithValue("@id", local);
            await rename.ExecuteNonQueryAsync(Ct);
        }

        FakeUser clash = harness.Directory.Add($"local@{suffix}");
        FakeUser fine = harness.Directory.Add($"fine@{suffix}");

        Assert.Equal(SyncRunOutcome.Completed, await harness.Syncer.RunAsync(source, Ct));

        Assert.Equal([DirectoryAccount.FormatExternalId(fine.ObjectGuid)], (await harness.UsersAsync(source)).Keys);
        using JsonDocument report = JsonDocument.Parse((await harness.LatestReportAsync(source))!);
        JsonElement error = Assert.Single(report.RootElement.GetProperty("errors").EnumerateArray());
        Assert.Equal("name_collision", error.GetProperty("kind").GetString());
        Assert.Equal(DirectoryAccount.FormatExternalId(clash.ObjectGuid), error.GetProperty("objectGuid").GetString());
        Assert.Equal(local, error.GetProperty("conflictingUserId").GetGuid());

        // The sign-in refresh refuses it the same way instead of failing on the index.
        Assert.Equal(DirectoryCredentialStatus.InvalidCredentials, (await harness.Verifier.VerifyAsync(clash.Upn!, clash.Password, Ct)).Status);
        Assert.Single(await harness.UsersAsync(source));
    }

    [RequiresSqlServerFact]
    public async Task A_sign_in_refresh_during_the_read_is_not_undone_by_the_apply()
    {
        await using var harness = new DirectoryHarness(fixture);
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        harness.Directory.Add($"stays@{suffix}");
        FakeUser returning = harness.Directory.Add($"returning@{suffix}");
        await harness.Syncer.RunAsync(source, Ct);
        returning.Disabled = true;
        await harness.Syncer.RunAsync(source, Ct);
        Assert.Equal(UserState.Disabled, (await harness.UsersAsync(source))[DirectoryAccount.FormatExternalId(returning.ObjectGuid)].State);

        // While the next sync is reading: a new employee signs in, and the returning one is enabled again and signs in.
        FakeUser? newcomer = null;
        Guid newcomerId = Guid.Empty;
        Guid returningId = Guid.Empty;
        harness.Directory.AfterLastPage = async () =>
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            newcomer = harness.Directory.Add($"newcomer@{suffix}");
            returning.Disabled = false;
            DirectoryCredentialResult signIn = await harness.Verifier.VerifyAsync(newcomer.Upn!, newcomer.Password, Ct);
            Assert.Equal(DirectoryCredentialStatus.Verified, signIn.Status);
            newcomerId = signIn.User!.UserId;
            DirectoryUser? back = await harness.Resolver.FindByExternalIdAsync(source, DirectoryAccount.FormatExternalId(returning.ObjectGuid), Ct);
            Assert.Equal(UserState.Active, back!.State);
            returningId = back.UserId;
            await harness.AddSessionAsync(newcomerId);
            await harness.AddSessionAsync(returningId);
        };

        Assert.Equal(SyncRunOutcome.Completed, await harness.Syncer.RunAsync(source, Ct));

        Assert.Null(harness.Directory.AfterLastPage);
        Dictionary<string, DbUser> users = await harness.UsersAsync(source);
        Assert.Equal(UserState.Active, users[DirectoryAccount.FormatExternalId(newcomer!.ObjectGuid)].State);
        Assert.Equal(UserState.Active, users[DirectoryAccount.FormatExternalId(returning.ObjectGuid)].State);
        Assert.DoesNotContain(harness.Revoker.UserRevocations, r => r.UserId == newcomerId || r.UserId == returningId);

        // The next sync reads them and has nothing to change.
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.Syncer.RunAsync(source, Ct);
        Assert.All((await harness.UsersAsync(source)).Values, u => Assert.Equal(UserState.Active, u.State));
    }

    [RequiresSqlServerFact]
    public async Task A_failed_apply_writes_a_failed_report()
    {
        await using var harness = new DirectoryHarness(fixture, new Dictionary<string, string?> { ["Yanki:Identity:Directory:WriteLockTimeout"] = "00:00:01" });
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        harness.Directory.Add($"one@{suffix}");
        await harness.Syncer.RunAsync(source, Ct);

        // Another writer holds the home domain's write lock for longer than the sync waits.
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        await using SqlConnection other = await fixture.OpenAsync(Ct);
        await using (SqlTransaction holding = (SqlTransaction)await other.BeginTransactionAsync(Ct))
        {
            Assert.True(await SqlAppLock.TryAcquireTransactionLockAsync(other, holding, DirectoryStore.WriteLockResource(DirectoryHarness.HomeDomain), TimeSpan.Zero, Ct));
            await Assert.ThrowsAsync<TimeoutException>(() => harness.Syncer.RunAsync(source, Ct));
            await holding.RollbackAsync(Ct);
        }

        using JsonDocument report = JsonDocument.Parse((await harness.LatestReportAsync(source))!);
        Assert.Equal("failed", report.RootElement.GetProperty("status").GetString());
    }

    [RequiresSqlServerFact]
    public async Task A_directory_failure_part_way_changes_nothing_and_is_reported()
    {
        await using var harness = new DirectoryHarness(fixture, new Dictionary<string, string?> { ["Yanki:Identity:Directory:PageSize"] = "1" });
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        harness.Directory.Add($"one@{suffix}");
        harness.Directory.Add($"two@{suffix}");
        await harness.Syncer.RunAsync(source, Ct);

        // Fails on the second page: had it applied the first page only, "two" would vanish.
        harness.Directory.FailAfterPages = harness.Directory.PagesServed + 1;
        await Assert.ThrowsAsync<LdapOperationException>(() => harness.Syncer.RunAsync(source, Ct));

        Assert.All((await harness.UsersAsync(source)).Values, u => Assert.Equal(UserState.Active, u.State));
        using JsonDocument report = JsonDocument.Parse((await harness.LatestReportAsync(source))!);
        Assert.Equal("failed", report.RootElement.GetProperty("status").GetString());
    }

    [RequiresSqlServerFact]
    public async Task Mass_disappearance_trips_the_guard_instead_of_disabling_everyone()
    {
        await using var harness = new DirectoryHarness(fixture, new Dictionary<string, string?>
        {
            ["Yanki:Identity:Directory:VanishGuardMinimumUsers"] = "4",
            ["Yanki:Identity:Directory:MaxVanishedPercent"] = "25",
        });
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        for (int i = 0; i < 4; i++)
        {
            harness.Directory.Add($"g{i}@{suffix}");
        }

        await harness.Syncer.RunAsync(source, Ct);
        harness.Directory.Users.RemoveRange(0, 3); // a wrong base DN looks like this

        await harness.Syncer.RunAsync(source, Ct);

        Assert.All((await harness.UsersAsync(source)).Values, u => Assert.Equal(UserState.Active, u.State));
        Assert.Contains("vanish_guard", await harness.LatestReportAsync(source), StringComparison.Ordinal);
    }

    [RequiresSqlServerFact]
    public async Task Only_one_node_syncs_a_source_at_a_time()
    {
        await using var harness = new DirectoryHarness(fixture);
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(DirectoryHarness.NewSuffix()));

        // Another node holds the leader lock.
        await using SqlConnection other = await fixture.OpenAsync(Ct);
        Assert.True(await SqlAppLock.TryAcquireSessionLockAsync(other, DirectoryStore.SyncLockResource(source), TimeSpan.Zero, Ct));

        Assert.Equal(SyncRunOutcome.Skipped, await harness.Syncer.RunAsync(source, Ct));
        Assert.Empty(harness.Directory.Connections);

        // Once released, this node syncs, and gives the lock back even though its connection returns to the pool.
        await SqlAppLock.ReleaseSessionLockAsync(other, DirectoryStore.SyncLockResource(source));
        Assert.Equal(SyncRunOutcome.Completed, await harness.Syncer.RunAsync(source, Ct));
        Assert.True(await SqlAppLock.TryAcquireSessionLockAsync(other, DirectoryStore.SyncLockResource(source), TimeSpan.Zero, Ct));
    }

    [RequiresSqlServerFact]
    public async Task An_untrusted_forest_is_synced_with_its_bind_account_and_the_server_comes_from_the_config()
    {
        await using var harness = new DirectoryHarness(fixture);
        string suffix = DirectoryHarness.NewSuffix();
        string blob = await new ReversingSecretProtector().ProtectAsync("bind-secret", Ct);
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(
            suffix, extra: $"\"transport\":\"negotiate\",\"bindUser\":\"svc@{suffix}\",\"bindPasswordProtected\":\"{blob}\""));
        harness.Directory.BindAccounts[$"svc@{suffix}"] = "bind-secret";
        harness.Directory.Add($"user@{suffix}");

        Assert.Equal(SyncRunOutcome.Completed, await harness.Syncer.RunAsync(source, Ct));

        (LdapConnectionPlan plan, LdapCredential credential) = Assert.Single(harness.Directory.Connections);
        Assert.Equal(["dc1.corp.example", "dc2.corp.example"], plan.Servers.ToArray());
        Assert.Equal(389, plan.Port);
        Assert.True(plan.SignAndSeal);
        Assert.Equal(LdapBindMethod.Negotiate, plan.BindMethodFor(credential));
        Assert.Equal($"svc@{suffix}", Assert.IsType<LdapCredential.AccountCredential>(credential).UserName);
    }

    [RequiresSqlServerFact]
    public async Task Manual_trigger_is_deduplicated_and_the_worker_runs_it()
    {
        await using var harness = new DirectoryHarness(fixture);
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        harness.Directory.Add($"queued@{suffix}");
        var trigger = harness.Get<Yanki.Core.Identity.IDirectorySyncTrigger>();

        Guid job = await trigger.RequestSyncAsync(source, Ct);
        Assert.Equal(job, await trigger.RequestSyncAsync(source, Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(async () => await trigger.RequestSyncAsync(Guid.NewGuid(), Ct));

        // Registered by type since the worker is role-gated (AddHostedServiceForRole).
        var worker = harness.Get<DirectorySyncWorker>();
        while (await worker.RunClaimedAsync(Ct))
        {
            // Drain every queued sync of the test database (other tests may have left some).
        }

        Assert.Single(await harness.UsersAsync(source));
        Assert.Equal(2, await fixture.ScalarAsync<int>("SELECT state FROM jobs WHERE id = @id;", Ct, new SqlParameter("@id", job)));

        // Synced just now: not due. After the interval: due again.
        Assert.DoesNotContain(source, await DueSourcesAsync(worker));
        fixture.Clock.Advance(TimeSpan.FromMinutes(16));
        Assert.Contains(source, await DueSourcesAsync(worker));
    }

    private async Task<HashSet<Guid>> DueSourcesAsync(DirectorySyncWorker worker)
    {
        await worker.ScheduleDueAsync(Ct);
        await using SqlConnection connection = await fixture.OpenAsync(Ct);
        await using var command = new SqlCommand("SELECT payload FROM jobs WHERE type = 'ad-sync' AND state = 0;", connection);
        var due = new HashSet<Guid>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            if (DirectorySyncTrigger.ParsePayload(reader.GetString(0)) is { } id)
            {
                due.Add(id);
            }
        }

        return due;
    }
}
