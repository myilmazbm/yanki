using System.Net;
using System.Text.Json;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.Admin;

/// <summary>
/// Session listing and revocation, and the manual sync trigger. The change is made by the Core
/// contract (a SQL-writing fake revoker here) in its own transaction, outside any ambient transaction of
/// the admin API; the audit row is written right after the contract returns, and only for a change.
/// </summary>
public sealed class SessionAdminTests(AdminHostFixture host) : IClassFixture<AdminHostFixture>
{
    private static CancellationToken Ct => CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task Active_sessions_are_listed_and_revoked_one_by_one_with_an_audit_row()
    {
        (HttpClient client, Guid admin) = await host.AdminAsync(Ct);
        using (client)
        {
            Guid user = await host.CreateUserAsync(orgAdmin: false, Ct);
            Guid first = await host.CreateSessionAsync(user, Ct);
            Guid second = await host.CreateSessionAsync(user, Ct);
            await host.CreateSessionAsync(user, Ct, expiresIn: TimeSpan.FromDays(-1));

            using JsonDocument listed = JsonDocument.Parse(
                await client.GetStringAsync(new Uri($"/api/v1/admin/users/{user:D}/sessions", UriKind.Relative), Ct));
            Guid[] ids = [.. listed.RootElement.EnumerateArray().Select(session => session.GetProperty("id").GetGuid())];
            Assert.Equal(new[] { first, second }.Order(), ids.Order());
            Assert.Equal("ldap-bind", listed.RootElement[0].GetProperty("authMethod").GetString());
            Assert.False(listed.RootElement[0].TryGetProperty("tokenHash", out _));

            using HttpResponseMessage revoked = await Send(client, "DELETE", $"/api/v1/admin/sessions/{first:D}");
            using HttpResponseMessage again = await Send(client, "DELETE", $"/api/v1/admin/sessions/{first:D}");
            using HttpResponseMessage unknown = await Send(client, "DELETE", $"/api/v1/admin/sessions/{Guid.NewGuid():D}");
            Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            Assert.False(host.Revoker.SawAmbientTransaction);
            Assert.Contains(host.Revoker.Calls, call => call == (first, SessionRevocationReason.Administrator));

            using JsonDocument after = JsonDocument.Parse(
                await client.GetStringAsync(new Uri($"/api/v1/admin/users/{user:D}/sessions", UriKind.Relative), Ct));
            Assert.Equal([second], after.RootElement.EnumerateArray().Select(session => session.GetProperty("id").GetGuid()));

            // One row for the one change; the repeated call changed nothing and wrote nothing.
            AuditRow row = Assert.Single(await host.AuditByAsync(admin, Ct));
            Assert.Equal(("session.revoke", "session", first.ToString("D")), (row.Action, row.TargetType, row.TargetId));
            Assert.Contains(user.ToString("D"), row.Data, StringComparison.Ordinal);
            Assert.Null(row.ActorName);
        }
    }

    [RequiresSqlServerFact]
    public async Task All_sessions_of_a_user_are_revoked_with_one_audit_row()
    {
        (HttpClient client, Guid admin) = await host.AdminAsync(Ct);
        using (client)
        {
            Guid user = await host.CreateUserAsync(orgAdmin: false, Ct);
            await host.CreateSessionAsync(user, Ct);
            await host.CreateSessionAsync(user, Ct);

            using HttpResponseMessage response = await Send(client, "DELETE", $"/api/v1/admin/users/{user:D}/sessions");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(2, JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("revoked").GetInt32());

            using HttpResponseMessage none = await Send(client, "DELETE", $"/api/v1/admin/users/{user:D}/sessions");
            Assert.Equal(0, JsonDocument.Parse(await none.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("revoked").GetInt32());

            using HttpResponseMessage missing = await Send(client, "DELETE", $"/api/v1/admin/users/{Guid.NewGuid():D}/sessions");
            using HttpResponseMessage missingList = await Send(client, "GET", $"/api/v1/admin/users/{Guid.NewGuid():D}/sessions");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, missingList.StatusCode);

            AuditRow row = Assert.Single(await host.AuditByAsync(admin, Ct));
            Assert.Equal(("user.sessions.revoke", "user", user.ToString("D")), (row.Action, row.TargetType, row.TargetId));
            Assert.Contains("\"revoked\":2", row.Data, StringComparison.Ordinal);
        }
    }

    [RequiresSqlServerFact]
    public async Task A_revocation_that_fails_writes_no_audit_row()
    {
        (HttpClient client, Guid admin) = await host.AdminAsync(Ct);
        using (client)
        {
            Guid user = await host.CreateUserAsync(orgAdmin: false, Ct);
            Guid session = await host.CreateSessionAsync(user, Ct);

            host.Revoker.ThrowAfterWrite = true;
            try
            {
                using HttpResponseMessage response = await Send(client, "DELETE", $"/api/v1/admin/sessions/{session:D}");
                Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            }
            finally
            {
                host.Revoker.ThrowAfterWrite = false;
            }

            // Whatever the failing revoker committed is its own; the admin API records no change it was not told of.
            Assert.Empty(await host.AuditByAsync(admin, Ct));
        }
    }

    [RequiresSqlServerFact]
    public async Task A_revocation_whose_audit_row_cannot_be_written_stays_and_is_logged_as_an_error()
    {
        (HttpClient client, Guid admin) = await host.AdminAsync(Ct);
        using (client)
        {
            Guid user = await host.CreateUserAsync(orgAdmin: false, Ct);
            Guid session = await host.CreateSessionAsync(user, Ct);

            // The audit insert fails after the revoker committed (docs/admin-api.md "Plandan sapma").
            string trigger = "tr_refuse_admin_audit_" + Guid.NewGuid().ToString("N");
            await host.ExecuteAsync(
                $"CREATE TRIGGER {trigger} ON audit_logs AFTER INSERT AS " +
                $"IF EXISTS (SELECT 1 FROM inserted WHERE target_id = '{session:D}') THROW 50000, 'audit refused', 1;",
                Ct);
            try
            {
                using HttpResponseMessage response = await Send(client, "DELETE", $"/api/v1/admin/sessions/{session:D}");
                Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            }
            finally
            {
                await host.ExecuteAsync($"DROP TRIGGER {trigger};", CancellationToken.None);
            }

            // The change stands without its row, and the failure names the action and every id.
            Assert.Equal(1, await host.Database.ScalarAsync<int>(
                "SELECT COUNT(*) FROM sessions WHERE id = @id AND revoked_at IS NOT NULL;", Ct, new Microsoft.Data.SqlClient.SqlParameter("@id", session)));
            Assert.Empty(await host.AuditByAsync(admin, Ct));
            string error = Assert.Single(host.SessionAdminLog.Lines, line =>
                line.Contains("could not be written after the change was made", StringComparison.Ordinal) &&
                line.Contains(session.ToString("D"), StringComparison.Ordinal));
            Assert.StartsWith("Error ", error, StringComparison.Ordinal);
            Assert.Contains("session.revoke", error, StringComparison.Ordinal);
            Assert.Contains(admin.ToString("D"), error, StringComparison.Ordinal);
            Assert.Contains(host.SessionAdminLog.Lines, line =>
                line.StartsWith("Information ", StringComparison.Ordinal) &&
                line.Contains($"Session {session:D} of user {user:D} revoked by administrator {admin:D}", StringComparison.Ordinal));
        }
    }

    [RequiresSqlServerFact]
    public async Task A_manual_sync_is_queued_through_the_trigger_and_audited()
    {
        (HttpClient client, Guid admin) = await host.AdminAsync(Ct);
        using (client)
        {
            Guid source = host.Database.IdentitySourceId;
            using HttpResponseMessage accepted = await Send(client, "POST", $"/api/v1/admin/identity-sources/{source:D}/sync");
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
            Assert.Equal(
                FakeSyncTrigger.DeterministicJobId(source),
                JsonDocument.Parse(await accepted.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("jobId").GetGuid());
            Assert.False(host.SyncTrigger.SawAmbientTransaction);

            Guid unknown = Guid.NewGuid();
            host.SyncTrigger.Unknown[unknown] = true;
            using HttpResponseMessage missing = await Send(client, "POST", $"/api/v1/admin/identity-sources/{unknown:D}/sync");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

            AuditRow row = Assert.Single(await host.AuditByAsync(admin, Ct));
            Assert.Equal(("identity_source.sync", source.ToString("D")), (row.Action, row.TargetId));
            Assert.Contains(FakeSyncTrigger.DeterministicJobId(source).ToString("D"), row.Data, StringComparison.Ordinal);
        }
    }

    private static Task<HttpResponseMessage> Send(HttpClient client, string method, string path) =>
        AdminAuthorizationTests.SendAsync(client, method, path, body: null);
}
