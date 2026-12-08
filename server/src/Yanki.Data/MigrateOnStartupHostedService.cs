using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Data;

namespace Yanki.Data;

/// <summary>
/// Applies pending migrations before the node starts listening when
/// <c>Yanki:Database:MigrateOnStartup</c> is true.
/// </summary>
/// <remarks>
/// Hosted services start in registration order and <c>AddYankiData</c> runs before the web host
/// appends Kestrel, so the schema is current before the first request. The runner serializes across
/// nodes with a SQL Server application lock, so a rolling upgrade that starts several nodes at once
/// applies each migration exactly once; the others wait and then find nothing pending.
/// Production defaults keep this off and use <c>yanki migrate</c> as an explicit step.
/// <para>
/// A migration that rewrites a large table (<see cref="LargeTableMigrations"/>) never runs here when that table
/// holds more than <see cref="LargeTableRowThreshold"/> rows: rewriting it takes minutes to hours and holds
/// schema locks, which a service start (and a load balancer's health probe) must not wait for. The host then
/// refuses to start and names the explicit step, <c>yanki migrate</c>.
/// </para>
/// </remarks>
internal sealed partial class MigrateOnStartupHostedService(
    IServiceScopeFactory scopeFactory,
    SqlConnectionSource connections,
    IOptions<DatabaseOptions> options,
    ILogger<MigrateOnStartupHostedService> logger) : IHostedService
{
    /// <summary>Above this many rows in the rewritten table a large-table migration is left to <c>yanki migrate</c>.</summary>
    internal const long LargeTableRowThreshold = 100_000;

    /// <summary>Migrations that rewrite a large table (or rebuild one of its indexes), with that table.</summary>
    internal static readonly IReadOnlyDictionary<string, string> LargeTableMigrations = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Migrations.M2Chat.Id] = "messages",
        [Migrations.M4Files.Id] = "conversation_members",
    };

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.MigrateOnStartup)
        {
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var runner = scope.ServiceProvider.GetRequiredService<IMigrationRunner>();

        // The status read is the first step of the migration, not a request: it waits as the lock and the migration do
        // (a node must not fail its start because the database answered one read late).
        var status = runner is EfMigrationRunner ef
            ? await ef.GetStatusAsync(EfMigrationRunner.StartStatusCommandTimeout, cancellationToken)
            : await runner.GetStatusAsync(cancellationToken);
        if (status.DatabaseExists && status.Pending.Count == 0)
        {
            LogUpToDate(logger, status.Applied.Count);
            return;
        }

        if (status.DatabaseExists)
        {
            await RefuseLargeTableMigrationsAsync(status.Pending, cancellationToken);
        }

        LogApplying(logger, status.Pending.Count, status.DatabaseExists);
        await runner.MigrateAsync(cancellationToken);
        LogApplied(logger, status.Pending.Count);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task RefuseLargeTableMigrationsAsync(IReadOnlyList<string> pending, CancellationToken cancellationToken)
    {
        foreach (string migration in pending)
        {
            if (!LargeTableMigrations.TryGetValue(migration, out string? table))
            {
                continue;
            }

            long rows = await CountRowsAsync(table, cancellationToken);
            if (rows > LargeTableRowThreshold)
            {
                LogLargeTableMigrationRefused(logger, migration, table);
                throw new InvalidOperationException(
                    $"Migration {migration} rewrites the table '{table}', which holds more than {LargeTableRowThreshold} rows; " +
                    "it does not run at service start. Stop the nodes, run 'yanki migrate', then start them again.");
            }
        }
    }

    private async Task<long> CountRowsAsync(string table, CancellationToken cancellationToken)
    {
        // Metadata only (sys.partitions): no scan, no lock on the table.
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = connections.NewCommand(
            "SELECT COALESCE(SUM(p.rows), 0) FROM sys.partitions AS p WHERE p.object_id = OBJECT_ID(@table) AND p.index_id IN (0, 1);",
            connection);

        // A step of the start, like the status read before it: it waits as long as that read, not the hot-path budget.
        command.CommandTimeout = (int)EfMigrationRunner.StartStatusCommandTimeout.TotalSeconds;
        command.Parameters.Add("@table", System.Data.SqlDbType.NVarChar, 256).Value = "dbo." + table;
        object? value = await command.ExecuteScalarAsync(cancellationToken);
        return value is long count ? count : 0;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Database schema is up to date ({AppliedCount} migrations applied).")]
    private static partial void LogUpToDate(ILogger logger, int appliedCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Applying {PendingCount} pending migration(s) on startup (database exists: {DatabaseExists}).")]
    private static partial void LogApplying(ILogger logger, int pendingCount, bool databaseExists);

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied {PendingCount} migration(s) on startup.")]
    private static partial void LogApplied(ILogger logger, int pendingCount);

    [LoggerMessage(Level = LogLevel.Error, Message = "Migration {Migration} rewrites the large table {Table}; it is not applied on startup. Run 'yanki migrate'.")]
    private static partial void LogLargeTableMigrationRefused(ILogger logger, string migration, string table);
}
