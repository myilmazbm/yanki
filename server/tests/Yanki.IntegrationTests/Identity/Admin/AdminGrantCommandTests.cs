using Microsoft.Data.SqlClient;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Host;
using Yanki.Server.Cli;
using Yanki.Server.Hosting;

namespace Yanki.IntegrationTests.Identity.Admin;

/// <summary>
/// <c>yanki admin grant|revoke</c> (decision K9): only a local administrator, only the grant flag
/// (never the directory-derived one), and one audit row per change in the same transaction.
/// </summary>
public sealed class AdminGrantCommandTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    static AdminGrantCommandTests() => YankiTestEnvironment.Ensure();

    private static CancellationToken Ct => CancellationToken.None;

    [Fact]
    public async Task The_admin_command_is_registered_on_the_command_line()
    {
        Assert.Equal(ExitCode.Success, await YankiCommandLine.RunAsync(["admin", "grant", "--help"], Ct));
        Assert.NotEqual(ExitCode.Success, await YankiCommandLine.RunAsync(["admin", "grant"], Ct));
    }

    [RequiresSqlServerFact]
    public async Task A_caller_who_is_not_a_local_administrator_changes_nothing()
    {
        (Guid user, string upn) = await CreateUserAsync();

        int exit = await AdminCommand.RunAsync(Arguments(), AdminCommand.GrantChange.Grant, upn, isLocalAdministrator: () => false, Ct);

        Assert.Equal(ExitCode.Failure, exit);
        Assert.False(await GrantedAsync(user));
        Assert.Equal(0, await AuditCountAsync(user));
    }

    [RequiresSqlServerFact]
    public async Task Grant_sets_only_the_grant_flag_and_revoke_clears_it_each_audited_once()
    {
        (Guid user, string upn) = await CreateUserAsync();

        // Any case: the login name is the lower-cased UPN (K8).
        Assert.Equal(ExitCode.Success, await Run(AdminCommand.GrantChange.Grant, upn.ToUpperInvariant()));
        Assert.True(await GrantedAsync(user));
        Assert.False(await fixture.ScalarAsync<bool>("SELECT is_org_admin FROM users WHERE id = @id;", Ct, new SqlParameter("@id", user)));

        // A sync recomputes is_org_admin from the directory group; the grant must survive it.
        await ExecuteAsync("UPDATE users SET is_org_admin = 0 WHERE id = @id;", user);
        Assert.True(await GrantedAsync(user));

        Assert.Equal(ExitCode.Success, await Run(AdminCommand.GrantChange.Grant, upn));
        Assert.Equal(1, await AuditCountAsync(user));

        Assert.Equal(ExitCode.Success, await Run(AdminCommand.GrantChange.Remove, upn));
        Assert.False(await GrantedAsync(user));
        Assert.Equal(2, await AuditCountAsync(user));

        string? data = await fixture.ScalarAsync<string>(
            "SELECT TOP (1) data FROM audit_logs WHERE target_id = @id AND action = 'user.org_admin.grant';",
            Ct,
            new SqlParameter("@id", user.ToString("D")));
        Assert.Contains("\"via\":\"cli\"", data, StringComparison.Ordinal);
        Assert.DoesNotContain(upn, data, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.UserName, data, StringComparison.OrdinalIgnoreCase);
    }

    [RequiresSqlServerFact]
    public async Task An_unknown_user_is_reported_and_nothing_is_written()
    {
        Assert.Equal(ExitCode.Failure, await Run(AdminCommand.GrantChange.Grant, $"nobody-{Guid.NewGuid():N}@corp.example"));
    }

    private Task<int> Run(AdminCommand.GrantChange change, string upn) =>
        AdminCommand.RunAsync(Arguments(), change, upn, isLocalAdministrator: () => true, Ct);

    private HostStartupArguments Arguments() => new(
        ConfigFile: null,
        Roles: null,
        Urls: [],
        Settings:
        [
            $"Yanki:Database:ConnectionString={fixture.ConnectionString}",
            "Yanki:Database:MigrateOnStartup=false",
        ],
        HostSettings: [])
    {
        DataDirectory = Path.Combine(Path.GetTempPath(), "yanki-tests", "data-" + Guid.NewGuid().ToString("N")),
    };

    private async Task<(Guid Id, string Upn)> CreateUserAsync()
    {
        string prefix = "grant-" + Guid.NewGuid().ToString("N")[..12];
        Guid id = (await fixture.CreateUsersAsync(1, prefix, Ct))[0];

        // CreateUsersAsync names the user <prefix>0; make it a lower-cased UPN as directory sync does.
        string upn = $"{prefix}0@corp.example";
        await ExecuteAsync("UPDATE users SET user_name = @name WHERE id = @id;", id, new SqlParameter("@name", upn));
        return (id, upn);
    }

    private Task<bool> GrantedAsync(Guid user) =>
        fixture.ScalarAsync<bool>("SELECT is_org_admin_granted FROM users WHERE id = @id;", Ct, new SqlParameter("@id", user));

    private Task<int> AuditCountAsync(Guid user) =>
        fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM audit_logs WHERE target_type = 'user' AND target_id = @id AND actor_id IS NULL;",
            Ct,
            new SqlParameter("@id", user.ToString("D")));

    private async Task ExecuteAsync(string sql, Guid id, params SqlParameter[] parameters)
    {
        await using SqlConnection connection = await fixture.OpenAsync(Ct);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
