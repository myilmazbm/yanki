using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;
using Yanki.Data.Lineage;

namespace Yanki.Data.Diagnostics;

/// <summary>
/// The <c>sql</c> check of <c>yanki doctor</c>: can we reach the database, is it configured the way
/// the design assumes, and is the schema up to date.
/// </summary>
/// <remarks>
/// <c>READ_COMMITTED_SNAPSHOT</c> being off is reported as a warning rather than an error: the node
/// still works, but readers start blocking behind writers, which is exactly the failure mode Yanki's
/// read paths are designed to avoid. <c>AUTO_UPDATE_STATISTICS_ASYNC</c> off is a warning too: a synchronous
/// statistics update on messages stalls sends and deliveries for seconds (migration M2AsyncStatistics).
/// Pending migrations are a warning for the same reason - the node
/// may still be serving a compatible older schema during a rolling upgrade. A database that is
/// missing, not accessible, or has no migration applied at all is an error: there is no schema to
/// serve. The session lookups and the session end poll log in with an <c>Application Name</c> of their own
/// (<see cref="SqlConnectionSource.OpenSessionCheckAsync"/>); a login refused under that name is an error, because
/// a node then cannot check a session that is not in its cache. The line ends with whether the nodes notice a restore of
/// the database by themselves (<see cref="StoredLineage"/>) or <c>yanki lineage renew</c> is needed after one.
/// </remarks>
public sealed class SqlDoctorCheck(SqlConnectionSource connections, IServiceScopeFactory scopeFactory)
    : IDoctorCheck
{
    /// <summary>SQL Server: "Cannot open database requested by the login".</summary>
    private const int CannotOpenDatabaseError = 4060;

    private const string ProbeSql = """
        SELECT
            CONVERT(nvarchar(64), SERVERPROPERTY('ProductVersion')),
            CONVERT(nvarchar(128), SERVERPROPERTY('Edition')),
            d.is_read_committed_snapshot_on,
            d.compatibility_level,
            d.snapshot_isolation_state,
            d.is_auto_update_stats_async_on
        FROM sys.databases AS d
        WHERE d.database_id = DB_ID();
        """;

    /// <inheritdoc />
    public string Name => "sql";

    /// <summary>Whom this process logs in to SQL Server as: the configured SQL login, or its own Windows identity.</summary>
    private string CheckedAs()
    {
        if (connections.SqlLogin is { } login)
        {
            return $"SQL login '{login}'";
        }

        if (OperatingSystem.IsWindows())
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return identity.Name;
        }

        return $@"{Environment.UserDomainName}\{Environment.UserName}";
    }

    /// <inheritdoc />
    public async Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        // M4 (m4-lab-findings (c)): doctor connects as whoever runs it, usually an administrator, not as the service
        // account; the line says so, so that an OK here is not read as "the service can log in".
        string checkedAs = CheckedAs();
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["database"] = connections.DatabaseName,
            ["checkedAs"] = checkedAs,
        };
        string asWhom = $" (checked as {checkedAs}; the service connects as its own account: its /readyz says whether it can)";

        bool readCommittedSnapshot;
        bool asyncStatistics;
        try
        {
            await using var connection = await connections.OpenProbeAsync(cancellationToken);
            await using var command = new SqlCommand(ProbeSql, connection)
            {
                CommandTimeout = connections.CommandTimeoutSeconds,
            };

            await using var reader = await command.ExecuteReaderAsync(
                CommandBehavior.SingleRow | CommandBehavior.SingleResult,
                cancellationToken);

            if (!await reader.ReadAsync(cancellationToken))
            {
                return DoctorResult.Error("Connected, but the current database could not be described.", details);
            }

            details["productVersion"] = reader.GetString(0);
            details["edition"] = reader.GetString(1);
            readCommittedSnapshot = reader.GetBoolean(2);
            details["readCommittedSnapshot"] = readCommittedSnapshot ? "on" : "off";
            details["compatibilityLevel"] = reader.GetByte(3).ToString(CultureInfo.InvariantCulture);
            details["snapshotIsolation"] = reader.GetByte(4).ToString(CultureInfo.InvariantCulture);
            asyncStatistics = reader.GetBoolean(5);
            details["autoUpdateStatisticsAsync"] = asyncStatistics ? "on" : "off";
        }
        catch (SqlException ex) when (ex.Number == CannotOpenDatabaseError)
        {
            details["error"] = ex.Message;
            return DoctorResult.Error(
                $"Database '{connections.DatabaseName}' does not exist or is not accessible to this login; " +
                "run 'yanki migrate' to create it, or check the login's rights" + asWhom + ".",
                details);
        }
        catch (SqlException ex)
        {
            details["error"] = ex.Message;
            return DoctorResult.Error(
                $"Cannot reach SQL Server database '{connections.DatabaseName}'{asWhom}.",
                details);
        }
        catch (InvalidOperationException ex)
        {
            details["error"] = ex.Message;
            return DoctorResult.Error("The SQL Server connection string is not usable.", details);
        }

        details["sessionCheckApplicationName"] = connections.SessionCheckApplication;
        try
        {
            await using var connection = await connections.OpenSessionCheckProbeAsync(cancellationToken);
            await using var command = new SqlCommand("SELECT 1;", connection)
            {
                CommandTimeout = connections.CommandTimeoutSeconds,
            };

            await command.ExecuteScalarAsync(cancellationToken);
        }
        catch (SqlException ex)
        {
            details["error"] = ex.Message;
            return DoctorResult.Error(
                $"The main login works, but the session-check login (Application Name '{connections.SessionCheckApplication}') " +
                "was refused; a logon trigger or another rule keyed on APP_NAME() must allow it, or no session can be " +
                "checked outside the node's cache.",
                details);
        }

        int appliedCount;
        int pendingCount;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var runner = scope.ServiceProvider.GetRequiredService<IMigrationRunner>();
            var status = await runner.GetStatusAsync(cancellationToken);
            appliedCount = status.Applied.Count;
            pendingCount = status.Pending.Count;
            details["appliedMigrations"] = appliedCount.ToString(CultureInfo.InvariantCulture);
            details["pendingMigrations"] = pendingCount.ToString(CultureInfo.InvariantCulture);
        }
        catch (SqlException ex)
        {
            details["error"] = ex.Message;
            return DoctorResult.Error("Migration state could not be read.", details);
        }

        if (appliedCount == 0)
        {
            return DoctorResult.Error(
                $"Database '{connections.DatabaseName}' has no Yanki schema (no migration applied); run 'yanki migrate'.",
                details);
        }

        string restore = await DescribeRestoreAsync(details, cancellationToken);

        var problems = new List<string>(3);
        if (!readCommittedSnapshot)
        {
            problems.Add("READ_COMMITTED_SNAPSHOT is off (readers will block behind writers)");
        }

        if (!asyncStatistics)
        {
            problems.Add("AUTO_UPDATE_STATISTICS_ASYNC is off (a statistics update on a large table stalls the statements that need it)");
        }

        if (pendingCount > 0)
        {
            problems.Add($"{pendingCount} migration(s) pending (run 'yanki migrate')");
        }

        var summary = $"SQL Server {details["productVersion"]} ({details["edition"]}), " +
            $"database '{connections.DatabaseName}', checked as {checkedAs}";

        return problems.Count == 0
            ? DoctorResult.Ok($"{summary}: ready. {restore}", details)
            : DoctorResult.Warning($"{summary}: {string.Join("; ", problems)}. {restore}", details);
    }

    /// <summary>What the nodes wrote, not what the doctor's own account could read: the nodes' account decides.</summary>
    private async Task<string> DescribeRestoreAsync(Dictionary<string, string> details, CancellationToken cancellationToken)
    {
        const string Manual = "After a restore run 'yanki lineage renew' before the nodes start";
        SqlHistoryLineageStore.State state;
        try
        {
            await using var connection = await connections.OpenProbeAsync(cancellationToken);
            state = await SqlHistoryLineageStore.ReadStateAsync(connection, connections.CommandTimeoutSeconds, cancellationToken);
        }
        catch (SqlException)
        {
            details["restoreDetection"] = "unreadable";
            return $"{Manual}: whether the nodes notice one could not be read.";
        }

        (string detection, string sentence) = StoredLineage.Parse(state.Text) switch
        {
            _ when state.Replicated => ("manual", $"{Manual}: the database is in an availability group, where the nodes do not decide it."),
            null => ("not recorded", "Whether the nodes notice a restore is known once an api node has started on this version."),
            { Fork: null } => ("manual", $"{Manual}: the nodes' account has not recorded SQL Server's recovery fork (normal for 30 s after the first start or the command)."),
            { Fork: { } seen } when state.Fork is { } now && now != seen =>
                ("restore pending", "The database was restored and no api node has noticed it yet; a running one does within 30 s."),
            _ => ("automatic", "A restore of the database is noticed by the nodes themselves."),
        };
        details["restoreDetection"] = detection;
        return sentence;
    }
}
