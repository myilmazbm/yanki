using System.Data;
using System.Globalization;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Data.ValueGeneration;

namespace Yanki.Data.Jobs;

/// <summary>
/// The <c>jobs</c> table used as a queue.
/// </summary>
/// <remarks>
/// <para>
/// Claiming is one statement: a <c>TOP (n)</c> CTE over the filtered index with
/// <c>(ROWLOCK, READPAST, UPDLOCK)</c>, updated in place with an <c>OUTPUT</c> clause.
/// <c>UPDLOCK</c> takes the update lock at read time so two claimers never pick the same row,
/// <c>READPAST</c> makes the second claimer skip locked rows instead of blocking, and <c>ROWLOCK</c>
/// keeps the engine from escalating to a page or table lock and serialising the whole queue. The CTE
/// exists only so the claim can be ordered by <c>run_at</c>: without it, <c>UPDATE TOP (n)</c> has no
/// ORDER BY and the queue is only approximately FIFO.
/// </para>
/// <para>Backoff is 5 s doubling per attempt, capped at one hour; after <c>max_attempts</c> the job
/// is dead-lettered (<see cref="JobState.Dead"/>) rather than retried forever, whether the last
/// attempt failed or its worker vanished and the claim went stale.</para>
/// <para>
/// <c>attempts</c> is incremented by every claim and returned in <see cref="ClaimedJob"/>, so it is the
/// fencing token: Complete and Fail only touch a row that is still running with the caller's
/// attempts value.
/// </para>
/// </remarks>
[SuppressMessage(
    "Naming",
    "CA1711:Identifiers should not have incorrect suffix",
    Justification = "Implements IJobQueue; this is a queue and the suffix is the clearest name.")]
public sealed class SqlJobQueue(SqlConnectionSource connections, TimeProvider timeProvider) : IJobQueue
{
    private const string InsertColumns =
        "(id, type, payload, state, attempts, max_attempts, run_at, locked_by, locked_at, " +
        "dedupe_key, last_error, created_at, updated_at, completed_at)";

    private const string InsertValues =
        "(@new_id, @type, @payload, 0, 0, @max_attempts, @run_at, NULL, NULL, " +
        "@dedupe_key, NULL, @now, @now, NULL)";

    private const string EnqueueSql = $"""
        SET NOCOUNT ON;
        DECLARE @id uniqueidentifier;

        IF @dedupe_key IS NULL
        BEGIN
            INSERT INTO dbo.jobs {InsertColumns} VALUES {InsertValues};
            SET @id = @new_id;
        END
        ELSE
        BEGIN
            SELECT TOP (1) @id = j.id FROM dbo.jobs AS j
             WHERE j.dedupe_key = @dedupe_key AND j.state < 2;

            IF @id IS NULL
            BEGIN
                BEGIN TRY
                    INSERT INTO dbo.jobs {InsertColumns} VALUES {InsertValues};
                    SET @id = @new_id;
                END TRY
                BEGIN CATCH
                    IF ERROR_NUMBER() IN (2601, 2627)
                    BEGIN
                        SELECT TOP (1) @id = j.id FROM dbo.jobs AS j
                         WHERE j.dedupe_key = @dedupe_key AND j.state < 2;
                    END
                    ELSE
                    BEGIN
                        THROW;
                    END;

                    IF @id IS NULL
                    BEGIN
                        THROW;
                    END;
                END CATCH;
            END;
        END;

        SELECT @id;
        """;

    private const string CompleteSql = """
        SET NOCOUNT ON;
        UPDATE dbo.jobs
           SET state = 2, locked_by = NULL, locked_at = NULL, last_error = NULL,
               updated_at = @now, completed_at = @now
         WHERE id = @id AND state = 1 AND attempts = @attempts;
        SELECT @@ROWCOUNT;
        """;

    // Its own statement (the claim statement is a hot path and stays as it is): a seek on the primary key, fenced like
    // Complete and on the worker as well.
    private const string RenewSql = """
        SET NOCOUNT ON;
        UPDATE dbo.jobs
           SET locked_at = @now, updated_at = @now
         WHERE id = @id AND state = 1 AND attempts = @attempts AND locked_by = @worker;
        SELECT @@ROWCOUNT;
        """;

    // Seeks the filtered unique index on dedupe_key (state < 2), so at most one row qualifies. A row a claimer holds is
    // state 1 and is not touched; a claim running at the same moment holds the row's update lock, so this waits for it and
    // then finds state 1. READPAST is not used: skipping a locked row would skip exactly the row this is about.
    private const string CompletePendingSql = """
        SET NOCOUNT ON;
        UPDATE dbo.jobs
           SET state = 2, last_error = NULL, updated_at = @now, completed_at = @now
         WHERE dedupe_key = @dedupe_key AND state = 0;
        SELECT @@ROWCOUNT;
        """;

    // M5: a standing job's run ends by putting its own row back, pending (a seek on the primary key, fenced like Complete).
    // The row keeps its attempts (the fence); max_attempts moves with it, so only consecutive lost claims dead-letter it.
    private const string RescheduleSql = """
        SET NOCOUNT ON;
        UPDATE dbo.jobs
           SET state = 0, payload = @payload, run_at = @run_at, locked_by = NULL, locked_at = NULL, last_error = NULL,
               max_attempts = CASE WHEN attempts > 2147483647 - @max_attempts THEN 2147483647 ELSE attempts + @max_attempts END,
               updated_at = @now
         WHERE id = @id AND state = 1 AND attempts = @attempts;
        SELECT @@ROWCOUNT;
        """;

    // M5: a standing job at rest leaves no row. Seeks the filtered unique index on dedupe_key (state < 2), as
    // CompletePending does, and touches only a pending row that is overdue (a row a live worker keeps is never long overdue).
    private const string RemovePendingSql = """
        SET NOCOUNT ON;
        DELETE FROM dbo.jobs WHERE dedupe_key = @dedupe_key AND state = 0 AND run_at < @due_before;
        SELECT @@ROWCOUNT;
        """;

    // One statement: the SET expressions read the row's pre-update attempts, so the backoff and the
    // dead-letter decision cannot race a concurrent sweep or claim.
    private const string FailSql = """
        SET NOCOUNT ON;
        UPDATE dbo.jobs
           SET state = CASE WHEN attempts >= max_attempts THEN 3 ELSE 0 END,
               run_at = CASE WHEN attempts >= max_attempts THEN run_at
                             ELSE DATEADD(second,
                                          CASE WHEN attempts >= 10 THEN 3600
                                               WHEN attempts <= 1 THEN 5
                                               ELSE 5 * POWER(2, attempts - 1) END,
                                          @now) END,
               locked_by = NULL,
               locked_at = NULL,
               last_error = @error,
               updated_at = @now,
               completed_at = CASE WHEN attempts >= max_attempts THEN @now ELSE NULL END
        OUTPUT inserted.state
         WHERE id = @id AND state = 1 AND attempts = @attempts;
        """;

    // The typed sweep adds "AND type = @type"; both seek the running-jobs index on locked_at (the type is a residual:
    // running jobs are few). The released row keeps locked_at, the lost claim's last renewal: the next claim reads how long
    // ago that was (ClaimedJob.Idle; M5 P39 a). The index is filtered on state = 1, so the row leaves it all the same.
    private const string RequeueStaleSqlHead = """
        SET NOCOUNT ON;
        UPDATE dbo.jobs
           SET state = CASE WHEN attempts >= max_attempts THEN 3 ELSE 0 END,
               locked_by = NULL,
               last_error = CASE WHEN attempts >= max_attempts
                                 THEN N'Claim went stale on the last allowed attempt (worker lost).'
                                 ELSE last_error END,
               updated_at = @now,
               completed_at = CASE WHEN attempts >= max_attempts THEN @now ELSE NULL END
         WHERE state = 1 AND locked_at IS NOT NULL AND locked_at < @cutoff
        """;

    private const string RequeueStaleSql = RequeueStaleSqlHead + ";\nSELECT @@ROWCOUNT;";

    private const string RequeueStaleOfTypeSql = RequeueStaleSqlHead + " AND type = @type;\nSELECT @@ROWCOUNT;";

    /// <inheritdoc />
    public async Task<Guid> EnqueueAsync(
        string jobType,
        string payload,
        DateTimeOffset? runAt = null,
        string? dedupeKey = null,
        int maxAttempts = IJobQueue.DefaultMaxAttempts,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobType);
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);

        var now = SqlTime.UtcNow(timeProvider);

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connections.NewCommand(EnqueueSql, connection);

        command.Parameters.Add("@new_id", SqlDbType.UniqueIdentifier).Value = SequentialGuid.Next();
        command.Parameters.Add("@type", SqlDbType.NVarChar, 64).Value = jobType;
        command.Parameters.Add("@payload", SqlDbType.NVarChar, -1).Value = payload;
        command.Parameters.Add("@max_attempts", SqlDbType.Int).Value = maxAttempts;
        command.Parameters.Add("@dedupe_key", SqlDbType.NVarChar, 200).Value =
            (object?)dedupeKey ?? DBNull.Value;
        SqlTime.AddTimestamp(command, "@run_at", runAt?.UtcDateTime ?? now);
        SqlTime.AddTimestamp(command, "@now", now);

        var id = await command.ExecuteScalarAsync(cancellationToken);
        if (id is not Guid jobId)
        {
            throw new InvalidOperationException("The enqueue batch did not return a job id.");
        }

        return jobId;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ClaimedJob>> ClaimAsync(
        string workerId,
        IReadOnlyCollection<string> jobTypes,
        int maxJobs,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentNullException.ThrowIfNull(jobTypes);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxJobs, 1);

        var now = SqlTime.UtcNow(timeProvider);

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connections.NewCommand(BuildClaimSql(jobTypes.Count), connection);

        command.Parameters.Add("@max", SqlDbType.Int).Value = maxJobs;
        command.Parameters.Add("@worker", SqlDbType.NVarChar, 128).Value = workerId;
        SqlTime.AddTimestamp(command, "@now", now);

        var index = 0;
        foreach (var jobType in jobTypes)
        {
            command.Parameters.Add(TypeParameterName(index++), SqlDbType.NVarChar, 64).Value = jobType;
        }

        var claimed = new List<ClaimedJob>(maxJobs);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            claimed.Add(new ClaimedJob(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.GetInt32(4))
            {
                Idle = TimeSpan.FromMilliseconds(reader.GetInt64(5)),
            });
        }

        return claimed;
    }

    /// <inheritdoc />
    public async Task<bool> CompleteAsync(ClaimedJob claim, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);

        var now = SqlTime.UtcNow(timeProvider);

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connections.NewCommand(CompleteSql, connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = claim.Id;
        command.Parameters.Add("@attempts", SqlDbType.Int).Value = claim.Attempts;
        SqlTime.AddTimestamp(command, "@now", now);

        var affected = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt32(affected, CultureInfo.InvariantCulture) == 1;
    }

    /// <inheritdoc />
    public async Task<bool> RenewAsync(ClaimedJob claim, string workerId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);

        var now = SqlTime.UtcNow(timeProvider);

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connections.NewCommand(RenewSql, connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = claim.Id;
        command.Parameters.Add("@attempts", SqlDbType.Int).Value = claim.Attempts;
        command.Parameters.Add("@worker", SqlDbType.NVarChar, 128).Value = workerId;
        SqlTime.AddTimestamp(command, "@now", now);

        var affected = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt32(affected, CultureInfo.InvariantCulture) == 1;
    }

    /// <inheritdoc />
    public async Task<bool> CompletePendingAsync(string dedupeKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dedupeKey);

        var now = SqlTime.UtcNow(timeProvider);

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connections.NewCommand(CompletePendingSql, connection);
        command.Parameters.Add("@dedupe_key", SqlDbType.NVarChar, 200).Value = dedupeKey;
        SqlTime.AddTimestamp(command, "@now", now);

        var affected = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt32(affected, CultureInfo.InvariantCulture) == 1;
    }

    /// <inheritdoc />
    public async Task<bool> RescheduleAsync(
        ClaimedJob claim,
        string payload,
        DateTimeOffset runAt,
        int maxAttempts = IJobQueue.DefaultMaxAttempts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);

        var now = SqlTime.UtcNow(timeProvider);

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connections.NewCommand(RescheduleSql, connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = claim.Id;
        command.Parameters.Add("@attempts", SqlDbType.Int).Value = claim.Attempts;
        command.Parameters.Add("@payload", SqlDbType.NVarChar, -1).Value = payload;
        command.Parameters.Add("@max_attempts", SqlDbType.Int).Value = maxAttempts;
        SqlTime.AddTimestamp(command, "@run_at", runAt.UtcDateTime);
        SqlTime.AddTimestamp(command, "@now", now);

        var affected = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt32(affected, CultureInfo.InvariantCulture) == 1;
    }

    /// <inheritdoc />
    public async Task<bool> RemovePendingAsync(string dedupeKey, DateTimeOffset dueBefore, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dedupeKey);

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connections.NewCommand(RemovePendingSql, connection);
        command.Parameters.Add("@dedupe_key", SqlDbType.NVarChar, 200).Value = dedupeKey;
        SqlTime.AddTimestamp(command, "@due_before", dueBefore.UtcDateTime);

        var affected = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt32(affected, CultureInfo.InvariantCulture) == 1;
    }

    /// <inheritdoc />
    public async Task<JobState?> FailAsync(
        ClaimedJob claim,
        string errorMessage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(errorMessage);

        var now = SqlTime.UtcNow(timeProvider);

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connections.NewCommand(FailSql, connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = claim.Id;
        command.Parameters.Add("@attempts", SqlDbType.Int).Value = claim.Attempts;
        command.Parameters.Add("@error", SqlDbType.NVarChar, -1).Value = errorMessage;
        SqlTime.AddTimestamp(command, "@now", now);

        var state = await command.ExecuteScalarAsync(cancellationToken);
        return state is null or DBNull ? null : (JobState)Convert.ToInt32(state, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public Task<int> RequeueStaleAsync(TimeSpan lockTimeout, CancellationToken cancellationToken = default) =>
        RequeueStaleCoreAsync(RequeueStaleSql, jobType: null, lockTimeout, cancellationToken);

    /// <inheritdoc />
    public Task<int> RequeueStaleAsync(string jobType, TimeSpan lockTimeout, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobType);
        return RequeueStaleCoreAsync(RequeueStaleOfTypeSql, jobType, lockTimeout, cancellationToken);
    }

    private async Task<int> RequeueStaleCoreAsync(
        string sql,
        string? jobType,
        TimeSpan lockTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lockTimeout, TimeSpan.Zero);

        var now = SqlTime.UtcNow(timeProvider);

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connections.NewCommand(sql, connection);
        SqlTime.AddTimestamp(command, "@now", now);
        SqlTime.AddTimestamp(command, "@cutoff", now - lockTimeout);
        if (jobType is not null)
        {
            command.Parameters.Add("@type", SqlDbType.NVarChar, 64).Value = jobType;
        }

        var affected = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt32(affected, CultureInfo.InvariantCulture);
    }

    private static string TypeParameterName(int index) =>
        string.Create(CultureInfo.InvariantCulture, $"@type{index}");

    /// <summary>
    /// Builds the claim statement. Only the number of type placeholders varies; every value is still
    /// a parameter, so there is no string concatenation of user data anywhere. The last output column is
    /// <see cref="ClaimedJob.Idle"/>: SQL Server's clock less the row's last stamp before the claim (the lost claim's
    /// last renewal that a release kept, else the row's last write), from the claimed row itself; it adds one scalar
    /// over the claimed rows and changes neither the plan's access nor its reads (M5 P39 a).
    /// </summary>
    private static string BuildClaimSql(int typeCount)
    {
        var typeFilter = string.Empty;
        if (typeCount > 0)
        {
            var placeholders = new string[typeCount];
            for (var i = 0; i < typeCount; i++)
            {
                placeholders[i] = TypeParameterName(i);
            }

            typeFilter = $" AND j.type IN ({string.Join(", ", placeholders)})";
        }

        return $"""
            SET NOCOUNT ON;
            WITH due AS (
                SELECT TOP (@max)
                       j.id, j.type, j.payload, j.state, j.attempts, j.max_attempts,
                       j.locked_by, j.locked_at, j.updated_at
                FROM dbo.jobs AS j WITH (ROWLOCK, READPAST, UPDLOCK)
                WHERE j.state = 0 AND j.run_at <= @now{typeFilter}
                ORDER BY j.run_at, j.id
            )
            UPDATE due
               SET state = 1,
                   attempts = attempts + 1,
                   locked_by = @worker,
                   locked_at = @now,
                   updated_at = @now
            OUTPUT inserted.id, inserted.type, inserted.payload, inserted.attempts, inserted.max_attempts,
                   DATEDIFF_BIG(millisecond, COALESCE(deleted.locked_at, deleted.updated_at), SYSUTCDATETIME());
            """;
    }
}
