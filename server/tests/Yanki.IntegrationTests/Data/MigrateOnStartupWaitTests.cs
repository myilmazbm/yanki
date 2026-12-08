using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yanki.Data;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// A start that migrates (<c>Yanki:Database:MigrateOnStartup</c>) waits for a database that answers its first read late,
/// instead of ending the start. On a slow CI runner the read that begins such a start (the applied migrations) answered
/// after the request budget, and the node exited before its host started (m4-ci-server-tests-3). Own database, so the
/// lock held here disturbs no other test.
/// </summary>
public sealed class MigrateOnStartupWaitTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private const int CommandTimeoutSeconds = 1;

    [RequiresSqlServerFact]
    public async Task A_migrating_start_waits_for_a_status_read_held_beyond_the_command_timeout()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        CancellationToken ct = cts.Token;

        // Another session holds a schema lock on the history table: the start's read waits behind it, whatever the
        // isolation level (a schema lock blocks row versioning readers too).
        await using SqlConnection holder = await fixture.OpenAsync(ct);
        var holderSession = Convert.ToInt16(await ScalarAsync(holder, null, "SELECT @@SPID;", ct), System.Globalization.CultureInfo.InvariantCulture);
        await using var hold = (SqlTransaction)await holder.BeginTransactionAsync(ct);
        await using (var rebuild = new SqlCommand("ALTER TABLE [__EFMigrationsHistory] REBUILD;", holder, hold))
        {
            await rebuild.ExecuteNonQueryAsync(ct);
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddYankiData(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Yanki:Database:ConnectionString"] = fixture.ConnectionString,
                ["Yanki:Database:MigrateOnStartup"] = "true",
                ["Yanki:Database:CommandTimeoutSeconds"] = CommandTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            })
            .Build());
        await using ServiceProvider provider = services.BuildServiceProvider();
        IHostedService migrator = provider.GetServices<IHostedService>().Single(s => s.GetType().Name == "MigrateOnStartupHostedService");

        Task start = migrator.StartAsync(ct);

        // Wait for exactly the state under test: the start's read is blocked by the holder. Then keep it blocked for three
        // of its command timeouts; with the request budget it would have failed after the first.
        await WaitUntilBlockedByAsync(holderSession, start, ct);
        await Task.Delay(TimeSpan.FromSeconds(3 * CommandTimeoutSeconds), ct);
        Assert.False(start.IsCompleted, start.Exception?.ToString() ?? "the start finished while its read was still blocked");

        await hold.RollbackAsync(ct);
        await start.WaitAsync(ct);
    }

    private async Task WaitUntilBlockedByAsync(short holderSession, Task start, CancellationToken ct)
    {
        await using SqlConnection observer = await fixture.OpenAsync(ct);
        while (true)
        {
            Assert.False(start.IsCompleted, start.Exception?.ToString() ?? "the start finished without waiting for the lock");
            object? blocked = await ScalarAsync(
                observer,
                holderSession,
                "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @holder AND database_id = DB_ID();",
                ct);
            if (blocked is int count && count > 0)
            {
                return;
            }

            await Task.Delay(50, ct);
        }
    }

    private static async Task<object?> ScalarAsync(SqlConnection connection, short? holder, string sql, CancellationToken ct)
    {
        await using var command = new SqlCommand(sql, connection);
        if (holder is { } session)
        {
            command.Parameters.Add("@holder", System.Data.SqlDbType.SmallInt).Value = session;
        }

        return await command.ExecuteScalarAsync(ct);
    }
}
