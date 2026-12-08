using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Yanki.Data.Diagnostics;

/// <summary>
/// Readiness probe for SQL Server: registered as <c>sql</c> with tag <c>ready</c>.
/// </summary>
/// <remarks>
/// <para>It runs one query with a hard two second budget. A readiness probe answers "should the load
/// balancer send this node traffic", and a node that cannot reach SQL Server within two seconds
/// cannot serve a single message, so the probe fails fast instead of holding the probe request open.
/// The same round trip checks that at least one migration has been applied: a reachable database
/// without the schema is not ready either, including one whose first migration failed after EF had
/// created the (still empty) history table. Pending migrations are deliberately not checked here (a
/// node may serve a compatible older schema during a rolling upgrade); <c>yanki doctor</c> reports
/// them.</para>
/// <para>M4 (m4-lab-findings (c)): a refused login or a database the service account cannot open is named as such. SQL
/// Server answers both at once, but SqlClient treats "cannot open database" (4060) as transient and waits its connect
/// retry interval (10 s) before trying again, so the pooled open outlasts the budget and the answer used to be "did not
/// answer within 2 s". When the open runs out of time, one unpooled open without retries (the one <c>yanki doctor</c>
/// uses) is made, with its own two second budget, to learn the cause. What it learned (a refusal, or nothing) is kept
/// for <see cref="CauseWindow"/> per connection source, and the probes in that window answer from it: at most one extra
/// unpooled open per window, so a plain outage (the network, an exhausted pool) costs each probe the two second budget,
/// not twice that. A pooled open that succeeds forgets the cause at once. The answer is anonymous (<c>/readyz</c> is not authenticated): it carries the SQL error number and what it means, never the
/// account, the server, the database or the connection string. The node log carries the error number (event
/// <see cref="CauseEventId"/>, written when the cause changes, not on every probe).</para>
/// </remarks>
public sealed partial class SqlHealthCheck(
    SqlConnectionSource connections,
    ILogger<SqlHealthCheck>? logger = null,
    TimeProvider? timeProvider = null) : IHealthCheck
{
    /// <summary>The event id of the line that names a new readiness failure cause with its SQL error number.</summary>
    public const int CauseEventId = 1093;

    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(2);

    /// <summary>How long what the unpooled open learned answers the probes before it is asked again.</summary>
    internal static readonly TimeSpan CauseWindow = TimeSpan.FromSeconds(30);

    /// <summary>SQL errors that mean the login itself was refused: failed, untrusted domain, disabled, locked out, password expired or to be changed.</summary>
    private static readonly int[] LoginRefused = [18456, 18452, 18470, 18486, 18487, 18488];

    /// <summary>SQL errors that mean the login worked but the database cannot be opened for it.</summary>
    private static readonly int[] DatabaseRefused = [4060, 4064, 916];

    /// <summary>SQL errors that mean the database is open but a statement is not permitted (no read right).</summary>
    private static readonly int[] PermissionRefused = [229, 230];

    // Deferred name resolution keeps the ELSE branch from compiling when the table does not exist.
    private const string ProbeSql =
        "IF OBJECT_ID(N'dbo.__EFMigrationsHistory') IS NULL SELECT 0 " +
        "ELSE SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory) THEN 1 ELSE 0 END;";

    // The check is created for every probe (AddCheck<T>), so what outlives a probe lives with the connection source,
    // which is one per node (and one per test that builds its own).
    private static readonly ConditionalWeakTable<SqlConnectionSource, CauseState> s_states = new();

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly CauseState _state = s_states.GetValue(connections, static _ => new CauseState());

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Budget);

        bool opened = false;
        try
        {
            await using var connection = await connections.OpenAsync(timeout.Token);
            opened = true;
            await using var command = new SqlCommand(ProbeSql, connection) { CommandTimeout = 2 };
            var schemaPresent = Convert.ToInt32(await command.ExecuteScalarAsync(timeout.Token), CultureInfo.InvariantCulture) == 1;
            _state.Forget();
            return schemaPresent
                ? HealthCheckResult.Healthy("SQL Server reachable.")
                : HealthCheckResult.Unhealthy("The Yanki schema has not been created in this database; run 'yanki migrate'.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (!opened && await KnownRefusalAsync(cancellationToken) is { } refused)
            {
                return refused;
            }

            return HealthCheckResult.Unhealthy(
                $"SQL Server did not answer within {Budget.TotalSeconds:0} s; if the database has not been created " +
                "yet, run 'yanki migrate'; 'yanki doctor' shows the cause.");
        }
        catch (SqlException ex)
        {
            return Refusal(ex) ?? HealthCheckResult.Unhealthy("SQL Server is not reachable.", ex);
        }
        catch (InvalidOperationException ex)
        {
            return HealthCheckResult.Unhealthy("The SQL Server connection could not be opened.", ex);
        }
    }

    /// <summary>
    /// Why the pooled open ran out of time, as the unpooled open learned it within <see cref="CauseWindow"/>; the open is
    /// made again only when the window has passed and no other probe is making it. Null when nothing was learned.
    /// </summary>
    private async Task<HealthCheckResult?> KnownRefusalAsync(CancellationToken cancellationToken)
    {
        long now = _time.GetTimestamp();
        Learned? learned = Volatile.Read(ref _state.Learned);
        if (learned is not null && _time.GetElapsedTime(learned.At, now) < CauseWindow)
        {
            return learned.Result;
        }

        if (Interlocked.CompareExchange(ref _state.Probing, 1, 0) != 0)
        {
            return learned?.Result; // Another probe asks now; until it knows, the previous answer stands.
        }

        try
        {
            HealthCheckResult? result = await ProbeRefusalAsync(cancellationToken);
            if (!cancellationToken.IsCancellationRequested)
            {
                Volatile.Write(ref _state.Learned, new Learned(now, result));
            }

            return result;
        }
        finally
        {
            Volatile.Write(ref _state.Probing, 0);
        }
    }

    /// <summary>One unpooled open without retries, to learn why the pooled open ran out of time; null when it says nothing.</summary>
    private async Task<HealthCheckResult?> ProbeRefusalAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Budget);
        try
        {
            await using var connection = await connections.OpenProbeAsync(timeout.Token);
            return null; // It opens now: the pool was busy or the server slow; the budget's answer stands.
        }
        catch (SqlException ex)
        {
            return Refusal(ex);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The readiness answer for a refused login, database or read right; null for any other SQL error.</summary>
    private HealthCheckResult? Refusal(SqlException ex)
    {
        int? database = First(ex, DatabaseRefused);
        int? login = database is null ? First(ex, LoginRefused) : null;
        int? permission = database is null && login is null ? First(ex, PermissionRefused) : null;
        string? description = (database, login, permission) switch
        {
            ({ } number, _, _) => string.Format(CultureInfo.InvariantCulture,
                "SQL Server accepted this node's login but would not open the database for it (SQL error {0}): the " +
                "service account has no user in the database, or the database does not exist yet. The DBA creates the user " +
                "(docs/operations.md 4.1, SQL permissions). 'yanki doctor' run by an administrator does not see this: it " +
                "connects as that administrator.", number),
            (_, { } number, _) => string.Format(CultureInfo.InvariantCulture,
                "SQL Server refused this node's login (SQL error {0}): the service account has no login on the server, " +
                "or it is disabled or locked. The DBA creates or enables it (docs/operations.md 4.1, SQL permissions).", number),
            (_, _, { } number) => string.Format(CultureInfo.InvariantCulture,
                "The service account opened the database but may not read it (SQL error {0}): it needs db_datareader " +
                "and db_datawriter (docs/operations.md 4.1, SQL permissions).", number),
            _ => null,
        };

        if (description is null)
        {
            return null;
        }

        int cause = database ?? login ?? permission ?? 0;
        if (Interlocked.Exchange(ref _state.LastLogged, cause) != cause)
        {
            LogCause(_logger, cause);
        }

        return HealthCheckResult.Unhealthy(description, ex);
    }

    private static int? First(SqlException ex, int[] numbers)
    {
        foreach (SqlError error in ex.Errors)
        {
            if (Array.IndexOf(numbers, error.Number) >= 0)
            {
                return error.Number;
            }
        }

        return Array.IndexOf(numbers, ex.Number) >= 0 ? ex.Number : null;
    }

    /// <summary>What an unpooled open learned (a refusal, or null for nothing) and when (a <see cref="TimeProvider"/> timestamp).</summary>
    private sealed record Learned(long At, HealthCheckResult? Result);

    /// <summary>The readiness state of one connection source that outlives a probe.</summary>
    private sealed class CauseState
    {
        public Learned? Learned;
        public int Probing;
        public int LastLogged;

        /// <summary>The pooled open worked: what was learned and what was logged no longer hold.</summary>
        public void Forget()
        {
            Volatile.Write(ref Learned, null);
            Volatile.Write(ref LastLogged, 0);
        }
    }

    [LoggerMessage(EventId = CauseEventId, Level = LogLevel.Warning,
        Message = "Readiness: SQL Server refuses this node's service account (SQL error {SqlErrorNumber}); /readyz answers 503 until the DBA grants access (docs/operations.md 4.1).")]
    private static partial void LogCause(ILogger logger, int sqlErrorNumber);
}
