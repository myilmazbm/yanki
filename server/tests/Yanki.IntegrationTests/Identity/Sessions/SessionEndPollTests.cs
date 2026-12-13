using System.Transactions;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Yanki.Core.Sessions;
using Yanki.Identity.Sessions;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.Sessions;

/// <summary>
/// The end poll (decision K4) and the node-local cache it keeps honest: a revocation made anywhere
/// leaves the cache at the next poll and reaches the closer once; an expiry does too; a cache whose
/// poll is failing is not used; the poll statement seeks its two indexes.
/// </summary>
public sealed class SessionEndPollTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    [RequiresSqlServerFact]
    public async Task A_revocation_made_on_another_node_leaves_the_cache_at_the_next_poll_and_reaches_the_closer_once()
    {
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        Guid userId = (await fixture.CreateUsersAsync(1, "poll-revoke-", ct))[0];
        IssuedSession session = await parts.IssueAsync(userId, ct);

        await parts.Poller.PollOnceAsync(ct);
        Assert.NotNull(await parts.AuthenticateAsync(session.Token, ct));

        // Rename the user behind the cache's back: an answer with the old name came from the cache.
        await RenameAsync(userId, "renamed", ct);
        Assert.Equal("poll-revoke- 0", (await parts.AuthenticateAsync(session.Token, ct))!.DisplayName);

        // Another node revokes: only SQL changes here.
        await SessionParts.ExecuteAsync(fixture, "UPDATE sessions SET revoked_at = SYSUTCDATETIME() WHERE id = @id;", ct,
            new SqlParameter("@id", session.SessionId));

        await parts.Poller.PollOnceAsync(ct);
        Assert.Null(await parts.AuthenticateAsync(session.Token, ct));
        Assert.Equal([SessionEndReason.Revoked], parts.Closer.ReasonsFor(session.SessionId));

        // Later polls still read it (overlap window) but do not pass it on again.
        await parts.Poller.PollOnceAsync(ct);
        await parts.Poller.PollOnceAsync(ct);
        Assert.Single(parts.Closer.ReasonsFor(session.SessionId));
    }

    [RequiresSqlServerFact]
    public async Task A_local_revocation_closes_at_once_and_the_poll_does_not_repeat_it()
    {
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        Guid userId = (await fixture.CreateUsersAsync(1, "local-revoke-", ct))[0];
        IssuedSession one = await parts.IssueAsync(userId, ct);
        IssuedSession two = await parts.IssueAsync(userId, ct);
        IssuedSession three = await parts.IssueAsync(userId, ct);

        await parts.Poller.PollOnceAsync(ct);
        Assert.NotNull(await parts.AuthenticateAsync(one.Token, ct));

        Assert.True(await parts.Revoker.RevokeSessionAsync(one.SessionId, SessionRevocationReason.SignOut, ct));
        Assert.False(await parts.Revoker.RevokeSessionAsync(one.SessionId, SessionRevocationReason.SignOut, ct));
        Assert.Null(await parts.AuthenticateAsync(one.Token, ct));
        Assert.Equal(2, await parts.Revoker.RevokeUserSessionsAsync(userId, SessionRevocationReason.UserDisabled, ct));
        Assert.Equal(0, await parts.Revoker.RevokeUserSessionsAsync(userId, SessionRevocationReason.UserDisabled, ct));

        foreach (IssuedSession session in new[] { one, two, three })
        {
            Assert.Equal([SessionEndReason.Revoked], parts.Closer.ReasonsFor(session.SessionId));
        }

        await parts.Poller.PollOnceAsync(ct);
        foreach (IssuedSession session in new[] { one, two, three })
        {
            Assert.Single(parts.Closer.ReasonsFor(session.SessionId));
        }
    }

    [RequiresSqlServerFact]
    public async Task A_session_that_expires_is_dropped_and_closed_once()
    {
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        Guid userId = (await fixture.CreateUsersAsync(1, "poll-expire-", ct))[0];
        IssuedSession session = await parts.IssueAsync(userId, ct);
        DateTime soon = parts.Clock.GetUtcNow().UtcDateTime.AddMinutes(1);
        await SessionParts.ExecuteAsync(fixture, "UPDATE sessions SET expires_at = @at WHERE id = @id;", ct,
            new SqlParameter("@at", System.Data.SqlDbType.DateTime2) { Value = soon },
            new SqlParameter("@id", session.SessionId));

        await parts.Poller.PollOnceAsync(ct);
        Assert.NotNull(await parts.AuthenticateAsync(session.Token, ct));
        Assert.Empty(parts.Closer.ReasonsFor(session.SessionId));

        parts.Clock.Advance(TimeSpan.FromMinutes(2));
        await parts.Poller.PollOnceAsync(ct);
        Assert.Equal([SessionEndReason.Expired], parts.Closer.ReasonsFor(session.SessionId));
        Assert.Equal(0, parts.Cache.Count);

        parts.Clock.Advance(TimeSpan.FromMinutes(2));
        await parts.Poller.PollOnceAsync(ct);
        Assert.Single(parts.Closer.ReasonsFor(session.SessionId));
    }

    [RequiresSqlServerFact]
    public async Task The_cache_is_not_used_while_the_poll_is_not_succeeding()
    {
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        Guid userId = (await fixture.CreateUsersAsync(1, "trust-", ct))[0];
        IssuedSession session = await parts.IssueAsync(userId, ct);

        await parts.Poller.PollOnceAsync(ct);
        Assert.True(parts.Cache.IsTrusted);
        Assert.Equal("trust- 0", (await parts.AuthenticateAsync(session.Token, ct))!.DisplayName);
        await RenameAsync(userId, "renamed", ct);
        Assert.Equal("trust- 0", (await parts.AuthenticateAsync(session.Token, ct))!.DisplayName);

        // The poll has not succeeded for longer than the trust window: back to SQL.
        parts.Clock.Advance(parts.Options.CacheTrustWindow + TimeSpan.FromMilliseconds(1));
        Assert.False(parts.Cache.IsTrusted);
        Assert.Equal("renamed", (await parts.AuthenticateAsync(session.Token, ct))!.DisplayName);
    }

    [RequiresSqlServerFact]
    public async Task A_node_accepts_no_session_before_its_first_end_poll_succeeds()
    {
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        Guid userId = (await fixture.CreateUsersAsync(1, "first-poll-", ct))[0];
        IssuedSession session = await parts.IssueAsync(userId, ct);

        // The first poll fails: the session is not accepted (temporarily unavailable, not "no").
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => parts.Poller.PollOnceAsync(new CancellationToken(canceled: true)));
        await Assert.ThrowsAsync<SessionLookupUnavailableException>(async () => await parts.AuthenticateAsync(session.Token, ct));
        Assert.Equal(0, parts.Cache.Count);

        // Revoked on another node before this node's first window: nothing here may still accept it.
        await SessionParts.ExecuteAsync(fixture, "UPDATE sessions SET revoked_at = SYSUTCDATETIME() WHERE id = @id;", ct,
            new SqlParameter("@id", session.SessionId));
        await parts.Poller.PollOnceAsync(ct);
        Assert.Null(await parts.AuthenticateAsync(session.Token, ct));
        Assert.Equal(0, parts.Cache.Count);
    }

    [RequiresSqlServerFact]
    public async Task While_the_poll_fails_a_revoked_session_is_served_from_the_cache_at_most_one_trust_window()
    {
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        Guid userId = (await fixture.CreateUsersAsync(1, "poll-fails-", ct))[0];
        IssuedSession session = await parts.IssueAsync(userId, ct);

        await parts.Poller.PollOnceAsync(ct);
        Assert.NotNull(await parts.AuthenticateAsync(session.Token, ct));

        // Another node revokes; this node's next poll fails.
        await SessionParts.ExecuteAsync(fixture, "UPDATE sessions SET revoked_at = SYSUTCDATETIME() WHERE id = @id;", ct,
            new SqlParameter("@id", session.SessionId));
        parts.Clock.Advance(parts.Options.EndPollInterval);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => parts.Poller.PollOnceAsync(new CancellationToken(canceled: true)));

        // Within the trust window of the last successful poll's start the cache still answers ...
        parts.Clock.Advance(parts.Options.CacheTrustWindow - parts.Options.EndPollInterval);
        Assert.NotNull(await parts.AuthenticateAsync(session.Token, ct));

        // ... and not one moment longer: SQL says revoked.
        parts.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Null(await parts.AuthenticateAsync(session.Token, ct));

        // The next successful poll still reads the revocation the failed one missed.
        await parts.Poller.PollOnceAsync(ct);
        Assert.Equal([SessionEndReason.Revoked], parts.Closer.ReasonsFor(session.SessionId));
    }

    [RequiresSqlServerFact]
    public Task A_revocation_that_waits_on_a_row_lock_still_reaches_the_other_nodes() =>
        // Another writer holds the session row (a touch batch, a sweep, an admin transaction).
        RevocationWaitingOnALockReachesTheOtherNodeAsync("lock-wait-", "UPDATE sessions SET user_agent = user_agent WHERE id = @id;");

    [RequiresSqlServerFact]
    public Task A_revocation_that_waits_on_a_reader_holding_a_shared_lock_still_reaches_the_other_nodes() =>
        // A lock-based reader (SERIALIZABLE, HOLDLOCK, a default TransactionScope) holds an S lock on the
        // row. An update lock is compatible with it, so with UPDLOCK the wait moved into the UPDATE, after
        // its timestamp, and the other node missed the revocation (review finding m1-sessions R1).
        RevocationWaitingOnALockReachesTheOtherNodeAsync("shared-lock-", "SELECT COUNT(*) FROM sessions WITH (HOLDLOCK) WHERE id = @id;");

    private async Task RevocationWaitingOnALockReachesTheOtherNodeAsync(string prefix, string holdSql)
    {
        CancellationToken ct = CancellationToken.None;
        var revoking = new SessionParts(fixture.ConnectionString);
        var other = new SessionParts(fixture.ConnectionString, o =>
        {
            o.EndPollIntervalMs = 50;
            o.EndPollOverlapMs = 500;
        });
        Guid userId = (await fixture.CreateUsersAsync(1, prefix, ct))[0];
        IssuedSession session = await revoking.IssueAsync(userId, ct);
        await other.Poller.PollOnceAsync(ct);

        await using SqlConnection blocker = await fixture.OpenAsync(ct);
        await using SqlTransaction transaction = (SqlTransaction)await blocker.BeginTransactionAsync(ct);
        await using (var hold = new SqlCommand(holdSql, blocker, transaction))
        {
            hold.Parameters.AddWithValue("@id", session.SessionId);
            await hold.ExecuteNonQueryAsync(ct);
        }

        Task<bool> revoke = revoking.Revoker.RevokeSessionAsync(session.SessionId, SessionRevocationReason.Administrator, ct).AsTask();

        // The other node keeps polling for three times its overlap while the revocation waits.
        for (int i = 0; i < 6; i++)
        {
            await Task.Delay(250, ct);
            await other.Poller.PollOnceAsync(ct);
        }

        Assert.False(revoke.IsCompleted, "The revocation should be waiting for the lock.");
        await transaction.RollbackAsync(ct);
        Assert.True(await revoke);

        await other.Poller.PollOnceAsync(ct);
        Assert.Equal([SessionEndReason.Revoked], other.Closer.ReasonsFor(session.SessionId));
    }

    [RequiresSqlServerFact]
    public async Task A_revocation_commits_on_its_own_inside_a_caller_transaction()
    {
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        Guid userId = (await fixture.CreateUsersAsync(1, "ambient-", ct))[0];
        IssuedSession one = await parts.IssueAsync(userId, ct);
        IssuedSession two = await parts.IssueAsync(userId, ct);

        // The caller's transaction rolls back (no Complete): the revocations stand.
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            Assert.True(await parts.Revoker.RevokeSessionAsync(one.SessionId, SessionRevocationReason.Administrator, ct));
            Assert.Equal(1, await parts.Revoker.RevokeUserSessionsAsync(userId, SessionRevocationReason.UserDisabled, ct));
        }

        Assert.Equal(1, await SessionParts.SessionColumnAsync<int>(fixture, one.SessionId, RevokedFlag, ct));
        Assert.Equal(1, await SessionParts.SessionColumnAsync<int>(fixture, two.SessionId, RevokedFlag, ct));
    }

    [RequiresSqlServerFact]
    public async Task The_end_poll_seeks_the_revocation_and_expiry_indexes()
    {
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        Guid userId = (await fixture.CreateUsersAsync(1, "plan-", ct))[0];
        for (int i = 0; i < 20; i++)
        {
            await parts.IssueAsync(userId, ct);
        }

        await using SqlConnection connection = await fixture.OpenAsync(ct);
        await using (var on = new SqlCommand("SET STATISTICS XML ON;", connection))
        {
            await on.ExecuteNonQueryAsync(ct);
        }

        var plans = new List<XDocument>();
        await using (var command = new SqlCommand(SqlSessionStore.EndPollSql, connection))
        {
            command.Parameters.Add("@revokedAfter", System.Data.SqlDbType.DateTime2).Value = DateTime.UtcNow.AddSeconds(-2);
            command.Parameters.Add("@overlapMs", System.Data.SqlDbType.Int).Value = 2_000;
            command.Parameters.Add("@expiredAfter", System.Data.SqlDbType.DateTime2).Value = DateTime.UtcNow.AddSeconds(-1);
            command.Parameters.Add("@now", System.Data.SqlDbType.DateTime2).Value = DateTime.UtcNow;
            await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
            do
            {
                bool isPlan = reader.FieldCount == 1 && reader.GetName(0).Contains("Showplan", StringComparison.Ordinal);
                while (await reader.ReadAsync(ct))
                {
                    if (isPlan)
                    {
                        plans.Add(XDocument.Parse(reader.GetString(0)));
                    }
                }
            }
            while (await reader.NextResultAsync(ct));
        }

        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var sessionAccess = plans
            .SelectMany(plan => plan.Descendants(ns + "RelOp"))
            .Select(op => (Op: (string?)op.Attribute("PhysicalOp"), Object: op.Elements().Elements(ns + "Object").FirstOrDefault()))
            .Where(x => x.Object is not null && (string?)x.Object.Attribute("Table") == "[sessions]")
            .Select(x => (x.Op, Index: (string?)x.Object!.Attribute("Index")))
            .ToList();

        string seen = string.Join("; ", sessionAccess);
        Assert.True(sessionAccess.Contains(("Index Seek", "[IX_sessions_revoked_at]")), seen);
        Assert.True(sessionAccess.Contains(("Index Seek", "[IX_sessions_expires_at]")), seen);
        Assert.DoesNotContain(sessionAccess, x => x.Op is "Clustered Index Scan" or "Index Scan" or "Table Scan" or "Key Lookup");
    }

    private const string RevokedFlag = "CASE WHEN revoked_at IS NULL THEN 0 ELSE 1 END";

    private Task<int> RenameAsync(Guid userId, string name, CancellationToken ct) =>
        SessionParts.ExecuteAsync(fixture, "UPDATE users SET display_name = @n WHERE id = @id;", ct,
            new SqlParameter("@n", name), new SqlParameter("@id", userId));
}
