using Microsoft.Data.SqlClient;
using Yanki.Core.Diagnostics;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;
using Yanki.Identity.Directory;
using Yanki.Identity.Directory.Ldap;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.Directory;

/// <summary>
/// What the sign-in paths call: the LDAP credential verifier (with the section 4 LDAP rules), the
/// SID / external id resolver with its refresh of a user the sync has not seen yet, and the doctor check.
/// </summary>
public sealed class DirectoryLookupTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private const string AdminGroup = "CN=Yanki Admins,OU=Groups,DC=corp,DC=example";
    private static readonly CancellationToken Ct = CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task An_empty_password_is_refused_before_any_directory_is_contacted()
    {
        await using var harness = new DirectoryHarness(fixture);
        string suffix = DirectoryHarness.NewSuffix();
        await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        harness.Directory.Add($"empty@{suffix}");

        DirectoryCredentialResult result = await harness.Verifier.VerifyAsync($"empty@{suffix}", string.Empty, Ct);

        Assert.Equal(DirectoryCredentialStatus.InvalidCredentials, result.Status);
        Assert.Empty(harness.Directory.Connections);
    }

    [RequiresSqlServerFact]
    public async Task Only_a_configured_suffix_routes_and_only_to_that_sources_servers()
    {
        await using var harness = new DirectoryHarness(fixture);
        string suffix = DirectoryHarness.NewSuffix();
        await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        string disabledSuffix = DirectoryHarness.NewSuffix();
        await harness.CreateSourceAsync(DirectoryHarness.Config(disabledSuffix), enabled: false);

        // A server named in the user input is never contacted; an unknown or disabled source is "unknown".
        Assert.Equal(DirectoryCredentialStatus.UnknownSource,
            (await harness.Verifier.VerifyAsync("someone@evil.example", "pw", Ct)).Status);
        Assert.Equal(DirectoryCredentialStatus.UnknownSource,
            (await harness.Verifier.VerifyAsync($"someone@{disabledSuffix}", "pw", Ct)).Status);
        Assert.Equal(DirectoryCredentialStatus.InvalidCredentials,
            (await harness.Verifier.VerifyAsync("no-suffix", "pw", Ct)).Status);
        Assert.Empty(harness.Directory.Connections);

        await harness.Verifier.VerifyAsync($"someone@{suffix.ToUpperInvariant()}", "pw", Ct);
        (LdapConnectionPlan plan, _) = Assert.Single(harness.Directory.Connections);
        Assert.Equal(["dc1.corp.example", "dc2.corp.example"], plan.Servers.ToArray());
        Assert.True(plan.UseSsl);
        Assert.Equal(636, plan.Port);
    }

    [RequiresSqlServerFact]
    public async Task Bind_outcomes_map_to_statuses_and_success_provisions_the_user_from_its_own_connection()
    {
        await using var harness = new DirectoryHarness(fixture);
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix, AdminGroup));
        FakeUser alice = harness.Directory.Add($"Alice@{suffix}", false, AdminGroup);
        FakeUser locked = harness.Directory.Add($"locked@{suffix}");
        locked.Locked = true;
        harness.Directory.Add($"gone@{suffix}", disabled: true);

        Assert.Equal(DirectoryCredentialStatus.InvalidCredentials, (await harness.Verifier.VerifyAsync($"alice@{suffix}", "wrong", Ct)).Status);
        Assert.Equal(DirectoryCredentialStatus.InvalidCredentials, (await harness.Verifier.VerifyAsync($"nobody@{suffix}", "pw", Ct)).Status);
        Assert.Equal(DirectoryCredentialStatus.AccountLocked, (await harness.Verifier.VerifyAsync($"locked@{suffix}", locked.Password, Ct)).Status);
        Assert.Equal(DirectoryCredentialStatus.AccountDisabled, (await harness.Verifier.VerifyAsync($"gone@{suffix}", "Correct-Horse-1", Ct)).Status);

        DirectoryCredentialResult ok = await harness.Verifier.VerifyAsync($"alice@{suffix}", alice.Password, Ct);

        Assert.Equal(DirectoryCredentialStatus.Verified, ok.Status);
        Assert.Equal(source, ok.IdentitySourceId);
        Assert.NotNull(ok.User);
        Assert.Equal($"alice@{suffix}", ok.User.UserName);
        Assert.True(ok.User.IsOrgAdmin);
        Assert.Equal(UserState.Active, ok.User.State);
        Assert.Equal(ok.User.UserId, (await harness.UsersAsync(source))[DirectoryAccount.FormatExternalId(alice.ObjectGuid)].Id);

        // The bind and the lookup used the user's own credential, never the service identity.
        Assert.All(harness.Directory.Connections, c => Assert.IsType<LdapCredential.AccountCredential>(c.Credential));
        Assert.DoesNotContain("Correct-Horse-1", ok.ToString(), StringComparison.Ordinal);

        harness.Directory.FailConnect = LdapFailure.Unavailable;
        Assert.Equal(DirectoryCredentialStatus.SourceUnavailable, (await harness.Verifier.VerifyAsync($"alice@{suffix}", alice.Password, Ct)).Status);
    }

    [RequiresSqlServerFact]
    public async Task A_sid_unknown_to_sql_is_looked_up_and_provisioned_and_a_known_user_survives_an_outage()
    {
        await using var harness = new DirectoryHarness(fixture);
        await harness.DisableAllSourcesAsync();
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        FakeUser newcomer = harness.Directory.Add($"newcomer@{suffix}");

        DirectoryUser? user = await harness.Resolver.FindBySidAsync(newcomer.Sid!, Ct);

        Assert.NotNull(user);
        Assert.Equal(source, user.IdentitySourceId);
        Assert.Equal($"newcomer@{suffix}", user.UserName);
        Assert.Contains(harness.Directory.Searches, s => s.Filter.ToString().StartsWith("(&(objectCategory=person)(objectClass=user)(objectSid=\\01", StringComparison.Ordinal));

        // Disabled in AD since: the lookup refreshes, the user comes back Disabled and its sessions are revoked.
        newcomer.Disabled = true;
        user = await harness.Resolver.FindBySidAsync(newcomer.Sid!, Ct);
        Assert.Equal(UserState.Disabled, user!.State);
        Assert.Contains((user.UserId, SessionRevocationReason.UserDisabled), harness.Revoker.UserRevocations);

        // Directory down: a known user still resolves from SQL; an unknown one is a temporary failure.
        harness.Directory.FailConnect = LdapFailure.Unavailable;
        Assert.Equal(user.UserId, (await harness.Resolver.FindBySidAsync(newcomer.Sid!, Ct))!.UserId);
        await Assert.ThrowsAsync<DirectoryUnavailableException>(async () =>
            await harness.Resolver.FindBySidAsync("S-1-5-21-1-2-3-999999", Ct));

        harness.Directory.FailConnect = null;
        Assert.Null(await harness.Resolver.FindBySidAsync("S-1-5-21-1-2-3-999999", Ct));
        Assert.Null(await harness.Resolver.FindBySidAsync("not a sid", Ct));
    }

    [RequiresSqlServerFact]
    public async Task An_expired_account_is_disabled_on_every_sign_in_path()
    {
        await using var harness = new DirectoryHarness(fixture);
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        FakeUser guest = harness.Directory.Add($"guest@{suffix}");
        guest.AccountExpires = fixture.Clock.GetUtcNow().AddMinutes(1).ToFileTime();
        DirectoryCredentialResult before = await harness.Verifier.VerifyAsync(guest.Upn!, guest.Password, Ct);
        Assert.Equal(DirectoryCredentialStatus.Verified, before.Status);
        Guid id = before.User!.UserId;

        fixture.Clock.Advance(TimeSpan.FromMinutes(1));

        // LDAP form: the fake accepts the bind, like a domain controller whose clock is behind the node's.
        Assert.Equal(DirectoryCredentialStatus.AccountDisabled, (await harness.Verifier.VerifyAsync(guest.Upn!, guest.Password, Ct)).Status);

        // OIDC, then Negotiate (a Kerberos ticket issued before the date is still valid).
        DirectoryUser? byGuid = await harness.Resolver.FindByExternalIdAsync(source, DirectoryAccount.FormatExternalId(guest.ObjectGuid), Ct);
        Assert.Equal(UserState.Disabled, byGuid!.State);
        Assert.Equal((id, SessionRevocationReason.UserDisabled), Assert.Single(harness.Revoker.UserRevocations));
        DirectoryUser? bySid = await harness.Resolver.FindBySidAsync(guest.Sid!, Ct);
        Assert.Equal(UserState.Disabled, bySid!.State);
    }

    [RequiresSqlServerFact]
    public async Task A_known_user_gone_from_its_own_directory_resolves_disabled_and_loses_its_sessions()
    {
        await using var harness = new DirectoryHarness(fixture);
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        FakeUser leaver = harness.Directory.Add($"leaver@{suffix}");
        await harness.Syncer.RunAsync(source, Ct);
        Guid id = (await harness.UsersAsync(source))[DirectoryAccount.FormatExternalId(leaver.ObjectGuid)].Id;

        // Deleted in AD (or moved out of the base DN): a still-valid Kerberos ticket must not sign in as active.
        harness.Directory.Users.Remove(leaver);

        DirectoryUser? bySid = await harness.Resolver.FindBySidAsync(leaver.Sid!, Ct);
        Assert.Equal(id, bySid!.UserId);
        Assert.Equal(UserState.Disabled, bySid.State);
        Assert.Contains((id, SessionRevocationReason.UserDisabled), harness.Revoker.UserRevocations);

        DirectoryUser? byGuid = await harness.Resolver.FindByExternalIdAsync(source, DirectoryAccount.FormatExternalId(leaver.ObjectGuid), Ct);
        Assert.Equal(UserState.Disabled, byGuid!.State);

        // An outage is not a deletion: the stored user still resolves as it is.
        harness.Directory.Users.Add(leaver);
        harness.Directory.FailConnect = LdapFailure.Unavailable;
        Assert.Equal(UserState.Active, (await harness.Resolver.FindBySidAsync(leaver.Sid!, Ct))!.State);
    }

    [RequiresSqlServerFact]
    public async Task External_id_lookup_uses_the_object_guid_and_non_directory_sources_read_sql_only()
    {
        await using var harness = new DirectoryHarness(fixture);
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        FakeUser person = harness.Directory.Add($"person@{suffix}");

        DirectoryUser? user = await harness.Resolver.FindByExternalIdAsync(source, person.ObjectGuid.ToString("B").ToUpperInvariant(), Ct);
        Assert.NotNull(user);
        Assert.Equal($"person@{suffix}", user.UserName);

        Guid oidc = await harness.CreateSourceAsync("{}", kind: IdentitySourceKind.Oidc);
        int before = harness.Directory.Connections.Count;
        Assert.Null(await harness.Resolver.FindByExternalIdAsync(oidc, "subject-1", Ct));
        Assert.Equal(before, harness.Directory.Connections.Count);
        Assert.Null(await harness.Resolver.FindByExternalIdAsync(Guid.NewGuid(), "x", Ct));
    }

    [RequiresSqlServerFact]
    public async Task A_sign_in_whose_own_limit_runs_out_on_the_write_lock_reports_the_directory_unavailable()
    {
        // The sign-in limit is shorter than the lock wait, so it fires while sp_getapplock is still
        // waiting; SqlClient then throws SqlException, not OperationCanceledException (review m1-directory N1).
        await using var harness = new DirectoryHarness(fixture, new Dictionary<string, string?>
        {
            ["Yanki:Identity:Directory:SignInTimeout"] = "00:00:20",
            ["Yanki:Identity:Directory:WriteLockTimeout"] = "00:00:30",
        });
        await harness.DisableAllSourcesAsync();
        string suffix = DirectoryHarness.NewSuffix();
        await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        FakeUser newcomer = harness.Directory.Add($"newcomer@{suffix}");
        FakeUser other = harness.Directory.Add($"other@{suffix}");

        // A full sync of the same home domain is applying: it holds the write lock.
        await using SqlConnection holder = await fixture.OpenAsync(Ct);
        await using var holding = (SqlTransaction)await holder.BeginTransactionAsync(Ct);
        Assert.True(await SqlAppLock.TryAcquireTransactionLockAsync(
            holder, holding, DirectoryStore.WriteLockResource(DirectoryHarness.HomeDomain), TimeSpan.Zero, Ct));

        Task<DirectoryCredentialResult> verify = harness.Verifier.VerifyAsync($"newcomer@{suffix}", newcomer.Password, Ct).AsTask();
        await WaitForLockWaiterAsync();
        fixture.Clock.Advance(TimeSpan.FromSeconds(21));
        Assert.Equal(DirectoryCredentialStatus.SourceUnavailable, (await verify).Status);

        Task<DirectoryUser?> resolve = harness.Resolver.FindBySidAsync(other.Sid!, Ct).AsTask();
        await WaitForLockWaiterAsync();
        fixture.Clock.Advance(TimeSpan.FromSeconds(21));
        await Assert.ThrowsAsync<DirectoryUnavailableException>(() => resolve);
    }

    [RequiresSqlServerFact]
    public async Task Doctor_reports_each_enabled_source()
    {
        await using var harness = new DirectoryHarness(fixture);
        await harness.DisableAllSourcesAsync();
        Assert.Equal(DoctorSeverity.Ok, (await harness.AdCheck.RunAsync(Ct)).Severity);

        Guid source = await harness.CreateSourceAsync(DirectoryHarness.Config(DirectoryHarness.NewSuffix()));
        await harness.Syncer.RunAsync(source, Ct);
        DoctorResult ok = await harness.AdCheck.RunAsync(Ct);
        Assert.Equal(DoctorSeverity.Ok, ok.Severity);
        Assert.Contains("last sync succeeded", Assert.Single(ok.Details!).Value, StringComparison.Ordinal);

        harness.Directory.FailConnect = LdapFailure.Unavailable;
        DoctorResult down = await harness.AdCheck.RunAsync(Ct);
        Assert.Equal(DoctorSeverity.Error, down.Severity);
        Assert.Contains("Unavailable", Assert.Single(down.Details!).Value, StringComparison.Ordinal);
    }

    [RequiresSqlServerFact]
    public async Task Doctor_warns_about_a_source_that_does_not_see_the_end_dates_of_accounts()
    {
        await using var harness = new DirectoryHarness(fixture);
        await harness.DisableAllSourcesAsync();
        string suffix = DirectoryHarness.NewSuffix();
        harness.Directory.Add($"guest@{suffix}");

        // A domain controller whose accounts carry the attribute: as before. A disabled source is not reported.
        Guid plain = await harness.CreateSourceAsync(DirectoryHarness.Config(suffix));
        await harness.CreateSourceAsync(DirectoryHarness.Config(DirectoryHarness.NewSuffix(), extra: "\"globalCatalog\":true"), enabled: false);
        await harness.Syncer.RunAsync(plain, Ct);
        DoctorResult ok = await harness.AdCheck.RunAsync(Ct);
        Assert.Equal(DoctorSeverity.Ok, ok.Severity);
        Assert.Equal("1 source(s): 0 unreachable, 0 with sync problems.", ok.Message);
        Assert.EndsWith("min ago", Assert.Single(ok.Details!).Value, StringComparison.Ordinal);

        // The same source when the attribute stops coming (a read deny): the count of the last sync.
        harness.Directory.GlobalCatalog = true;
        await harness.Syncer.RunAsync(plain, Ct);
        DoctorResult denied = await harness.AdCheck.RunAsync(Ct);
        Assert.Equal(DoctorSeverity.Warning, denied.Severity);
        Assert.Contains("read 1 account(s) without an end date", Assert.Single(denied.Details!).Value, StringComparison.Ordinal);

        // A global catalog source: warned about before its first sync.
        await harness.DisableAllSourcesAsync();
        await harness.CreateSourceAsync(DirectoryHarness.Config(DirectoryHarness.NewSuffix(), extra: "\"globalCatalog\":true"));
        DoctorResult catalog = await harness.AdCheck.RunAsync(Ct);
        Assert.Equal(DoctorSeverity.Warning, catalog.Severity);
        Assert.Equal("1 source(s): 0 unreachable, 0 with sync problems, 1 without account end dates.", catalog.Message);
        Assert.Contains("not seen through the global catalog", Assert.Single(catalog.Details!).Value, StringComparison.Ordinal);
    }

    /// <summary>Waits until a request of this database waits for an application lock.</summary>
    private async Task WaitForLockWaiterAsync()
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (await fixture.ScalarAsync<int>(
                   "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT' AND resource_database_id = DB_ID();",
                   Ct) == 0)
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "Nothing waited for the directory write lock.");
            await Task.Delay(20, Ct);
        }
    }
}
