using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Yanki.Identity.Sessions;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Host;

namespace Yanki.IntegrationTests.Identity.Sessions;

/// <summary>
/// "Ready" means the node can serve a signed-in person: an <c>api</c> node's <c>/readyz</c> is not ready before its
/// first session end poll has succeeded (before it every session read from SQL is refused, K4), is ready from then on,
/// and stays ready when a later poll fails. A node without the role has no such check. Own database: the schema lock
/// held here on the sessions table disturbs no other test.
/// </summary>
public sealed class SessionReadinessTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    [RequiresSqlServerFact]
    public async Task An_api_node_is_ready_after_its_first_end_poll_and_stays_ready_when_a_later_poll_fails()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        CancellationToken ct = cts.Token;

        // Another session holds a schema lock on the sessions table: the end poll waits behind it (a schema lock blocks
        // row versioning readers too) and fails at its time limit, again and again, until the lock goes.
        await using SqlConnection holder = await fixture.OpenAsync(ct);
        short holderSession = await SessionOfAsync(holder, ct);
        SqlTransaction hold = await HoldSessionsAsync(holder, ct);

        await using SessionNodeHost node = await SessionNodeHost.StartAsync(fixture.ConnectionString, waitUntilReady: false);
        using HttpClient http = node.Server.CreateClient();
        SessionCache cache = node.Resolve<SessionCache>();

        // The state under test, made certain: the node's first poll is blocked by the holder, so it cannot have succeeded.
        await WaitUntilBlockedByAsync(holderSession, ct);
        Assert.False(cache.PollSucceededOnce);
        (HttpStatusCode before, JsonElement beforeSessions, string? beforeSql) = await ReadyAsync(http, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, before);
        Assert.Equal("Unhealthy", beforeSessions.GetProperty("status").GetString());
        Assert.Equal("Healthy", beforeSql);

        // The lock goes: the next poll succeeds and the node becomes ready.
        await hold.RollbackAsync(ct);
        await hold.DisposeAsync();
        await Readiness.WaitAsync(http, ct);
        Assert.True(cache.PollSucceededOnce);

        // Later polls fail (blocked past the cache's trust window, so the node no longer trusts its cache, K4): the node
        // stays ready. What a running node does then is K4's rule, not readiness.
        hold = await HoldSessionsAsync(holder, ct);
        await WaitUntilBlockedByAsync(holderSession, ct);
        while (cache.IsTrusted)
        {
            await Task.Delay(50, ct);
        }

        (HttpStatusCode after, JsonElement afterSessions, _) = await ReadyAsync(http, ct);
        Assert.Equal(HttpStatusCode.OK, after);
        Assert.Equal("Healthy", afterSessions.GetProperty("status").GetString());

        await hold.RollbackAsync(ct);
        await hold.DisposeAsync();
    }

    [RequiresSqlServerFact]
    public async Task A_node_without_the_api_role_has_no_sessions_check()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await using SessionNodeHost node = await SessionNodeHost.StartAsync(fixture.ConnectionString, ["Yanki:Node:Roles=push-relay"]);

        Assert.DoesNotContain(
            node.Resolve<IOptions<HealthCheckServiceOptions>>().Value.Registrations,
            static registration => registration.Name == SessionEndPollHealthCheck.Name);
        using HttpClient http = node.Server.CreateClient();
        using JsonDocument ready = JsonDocument.Parse(await Readiness.WaitAsync(http, cts.Token));
        Assert.DoesNotContain(
            ready.RootElement.GetProperty("checks").EnumerateArray(),
            static check => check.GetProperty("name").GetString() == SessionEndPollHealthCheck.Name);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Sessions, string? Sql)> ReadyAsync(HttpClient http, CancellationToken ct)
    {
        using HttpResponseMessage answer = await http.GetAsync(new Uri("/readyz", UriKind.Relative), ct);
        using JsonDocument body = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(ct));
        JsonElement[] checks = [.. body.RootElement.GetProperty("checks").EnumerateArray()];
        JsonElement sessions = checks.SingleOrDefault(static c => c.GetProperty("name").GetString() == SessionEndPollHealthCheck.Name);
        sessions = sessions.ValueKind == JsonValueKind.Undefined ? default : sessions.Clone();
        string? sql = checks.Single(static c => c.GetProperty("name").GetString() == "sql").GetProperty("status").GetString();
        return (answer.StatusCode, sessions, sql);
    }

    private static async Task<SqlTransaction> HoldSessionsAsync(SqlConnection holder, CancellationToken ct)
    {
        var hold = (SqlTransaction)await holder.BeginTransactionAsync(ct);
        await using var rebuild = new SqlCommand("ALTER TABLE dbo.sessions REBUILD;", holder, hold);
        await rebuild.ExecuteNonQueryAsync(ct);
        return hold;
    }

    private static async Task<short> SessionOfAsync(SqlConnection connection, CancellationToken ct)
    {
        await using var command = new SqlCommand("SELECT @@SPID;", connection);
        return Convert.ToInt16(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private async Task WaitUntilBlockedByAsync(short holderSession, CancellationToken ct)
    {
        await using SqlConnection observer = await fixture.OpenAsync(ct);
        await using var command = new SqlCommand(
            "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @holder AND database_id = DB_ID();",
            observer);
        command.Parameters.Add("@holder", System.Data.SqlDbType.SmallInt).Value = holderSession;
        while ((int)(await command.ExecuteScalarAsync(ct))! == 0)
        {
            await Task.Delay(20, ct);
        }
    }
}
