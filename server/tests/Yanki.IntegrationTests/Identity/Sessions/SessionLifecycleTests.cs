using System.Buffers.Text;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.Sessions;

/// <summary>
/// Tokens, lookups, lifetimes and the activity write against LocalDB with a fake clock
/// (docs/m1-plan.md section 4, "Token/oturum").
/// </summary>
public sealed class SessionLifecycleTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    [RequiresSqlServerFact]
    public async Task Every_sign_in_gets_a_new_32_byte_token_and_only_its_hash_is_stored()
    {
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        Guid userId = (await fixture.CreateUsersAsync(1, "token-", ct))[0];

        IssuedSession first = await parts.IssueAsync(userId, ct);
        IssuedSession second = await parts.IssueAsync(userId, ct);

        Assert.NotEqual(first.SessionId, second.SessionId);
        Assert.NotEqual(first.Token, second.Token);
        Assert.Equal(32, Base64Url.DecodeFromChars(first.Token).Length);
        Assert.DoesNotContain(first.Token, first.ToString(), StringComparison.Ordinal);

        string expectedHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(first.Token)));
        Assert.Equal(expectedHash, await SessionParts.SessionColumnAsync<string>(fixture, first.SessionId, "token_hash", ct));

        // The token itself is in no column of the row.
        Assert.Equal(0, await fixture.ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM sessions
            WHERE id = @id AND (token_hash = @t OR ip_address = @t OR user_agent = @t OR CAST(id AS nvarchar(36)) = @t);
            """,
            ct,
            new SqlParameter("@id", first.SessionId),
            new SqlParameter("@t", first.Token)));

        Assert.Equal((byte)SessionAuthMethod.LdapBind, await SessionParts.SessionColumnAsync<byte>(fixture, first.SessionId, "auth_method", ct));
        Assert.Equal(first.AbsoluteExpiresAt - first.ExpiresAt, TimeSpan.FromDays(60));
    }

    [RequiresSqlServerFact]
    public async Task No_session_is_issued_for_a_user_who_is_missing_or_not_active()
    {
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        Guid userId = (await fixture.CreateUsersAsync(1, "inactive-", ct))[0];
        await SessionParts.ExecuteAsync(fixture, "UPDATE users SET state = 1 WHERE id = @id;", ct, new SqlParameter("@id", userId));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await parts.IssueAsync(userId, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await parts.IssueAsync(Guid.CreateVersion7(), ct));
    }

    [RequiresSqlServerFact]
    public async Task Unknown_revoked_expired_and_disabled_user_tokens_are_refused_alike_and_leave_no_trace()
    {
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        Guid[] users = await fixture.CreateUsersAsync(2, "refused-", ct);

        IssuedSession valid = await parts.IssueAsync(users[0], ct);
        IssuedSession revoked = await parts.IssueAsync(users[0], ct);
        IssuedSession expired = await parts.IssueAsync(users[0], ct);
        IssuedSession disabled = await parts.IssueAsync(users[1], ct);

        Assert.True(await parts.Revoker.RevokeSessionAsync(revoked.SessionId, SessionRevocationReason.Administrator, ct));
        await SessionParts.ExecuteAsync(fixture, "UPDATE sessions SET expires_at = @at WHERE id = @id;", ct,
            new SqlParameter("@at", System.Data.SqlDbType.DateTime2) { Value = parts.Clock.GetUtcNow().UtcDateTime.AddSeconds(30) },
            new SqlParameter("@id", expired.SessionId));
        await SessionParts.ExecuteAsync(fixture, "UPDATE users SET state = 1 WHERE id = @id;", ct, new SqlParameter("@id", users[1]));

        // Far enough on that every one of them would be due an activity write if it were accepted.
        parts.Clock.Advance(TimeSpan.FromMinutes(10));
        DateTime[] lastSeenBefore = await LastSeenAsync([revoked, expired, disabled], ct);

        await parts.Poller.PollOnceAsync(ct);
        Assert.NotNull(await parts.AuthenticateAsync(valid.Token, ct));
        Assert.True(parts.Activity.Reader.TryRead(out Guid touched));
        Assert.Equal(valid.SessionId, touched);

        string unknown = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        foreach (string token in new[] { unknown, revoked.Token, expired.Token, disabled.Token })
        {
            Assert.Null(await parts.AuthenticateAsync(token, ct));
            Assert.Null(await parts.Authenticator.AuthenticateAsync(SessionCredential.Cookie(token), ct));
        }

        Assert.False(parts.Activity.Reader.TryRead(out _));
        Assert.Equal(1, parts.Cache.Count);
        await parts.Writer.FlushOnceAsync(ct);
        Assert.Equal(lastSeenBefore, await LastSeenAsync([revoked, expired, disabled], ct));
    }

    [RequiresSqlServerFact]
    public async Task Concurrent_lookups_share_few_statements_and_each_gets_its_own_answer()
    {
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        Guid[] users = await fixture.CreateUsersAsync(4, "wave-", ct);
        var valid = new List<IssuedSession>();
        for (int i = 0; i < 60; i++)
        {
            valid.Add(await parts.IssueAsync(users[i % users.Length], ct));
        }

        IssuedSession revoked = await parts.IssueAsync(users[0], ct);
        Assert.True(await parts.Revoker.RevokeSessionAsync(revoked.SessionId, SessionRevocationReason.Administrator, ct));
        await parts.Poller.PollOnceAsync(ct);
        string unknown = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

        // A reconnect wave in small: every lookup misses the cache at the same moment, one token twice.
        string[] tokens = [.. valid.Select(s => s.Token), revoked.Token, unknown, valid[0].Token];
        SessionPrincipal?[] answers = await Task.WhenAll(tokens.Select(t => parts.AuthenticateAsync(t, ct).AsTask()));

        for (int i = 0; i < valid.Count; i++)
        {
            Assert.Equal(valid[i].SessionId, answers[i]?.SessionId);
            Assert.Equal(users[i % users.Length], answers[i]?.UserId);
        }

        Assert.Null(answers[valid.Count]);
        Assert.Null(answers[valid.Count + 1]);
        Assert.Equal(valid[0].SessionId, answers[^1]?.SessionId);
        Assert.True(parts.Lookups.BatchCount <= 8, $"{tokens.Length} concurrent lookups took {parts.Lookups.BatchCount} statements.");
    }

    [RequiresSqlServerFact]
    public async Task A_token_without_the_issued_shape_is_refused_without_any_lookup()
    {
        CancellationToken ct = CancellationToken.None;

        // Any lookup against this endpoint hangs and then throws; a refusal without lookup returns null at once.
        using var silent = new SilentSqlEndpoint();
        var parts = new SessionParts(silent.ConnectionString, o => o.LookupTimeoutMs = 200);
        parts.MarkPolled();
        string valid = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

        string[] malformed =
        [
            string.Empty,
            "dev:alice",
            valid[..42],
            valid + "A",
            valid + "=",
            valid[..42] + "B",            // stray bits in the last character: a second spelling of 32 bytes
            "+" + valid[1..],
            "/" + valid[1..],
            valid[..20] + " " + valid[21..],
            valid[..20] + "ç" + valid[21..],
        ];

        foreach (string token in malformed)
        {
            var stopwatch = Stopwatch.StartNew();
            Assert.Null(await parts.AuthenticateAsync(token, ct));
            Assert.True(stopwatch.ElapsedMilliseconds < 150, $"A malformed token took {stopwatch.ElapsedMilliseconds} ms (a lookup?).");
        }

        Assert.False(parts.Activity.Reader.TryRead(out _));

        // The well-formed one is looked up: it waits on the silent endpoint until the lookup timeout.
        Task<SessionPrincipal?> lookup = parts.AuthenticateAsync(valid, ct).AsTask();
        parts.Clock.Advance(parts.Options.LookupTimeout);
        await Assert.ThrowsAsync<TimeoutException>(async () => await lookup);
    }

    [RequiresSqlServerFact]
    public async Task A_lookup_that_cannot_finish_in_time_is_a_temporary_failure_not_a_rejection()
    {
        using var silent = new SilentSqlEndpoint();
        var parts = new SessionParts(silent.ConnectionString, o => o.LookupTimeoutMs = 300);
        parts.MarkPolled();
        string token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

        // The bound runs on the injected clock: the lookup hangs until that clock passes it.
        var stopwatch = Stopwatch.StartNew();
        Task<SessionPrincipal?> lookup = parts.AuthenticateAsync(token, CancellationToken.None).AsTask();
        await Task.Delay(200);
        Assert.False(lookup.IsCompleted, "The lookup should still be waiting on the silent endpoint.");
        parts.Clock.Advance(parts.Options.LookupTimeout);
        await Assert.ThrowsAsync<TimeoutException>(async () => await lookup);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"The bounded lookup took {stopwatch.ElapsedMilliseconds} ms.");

        // A database that answers with an error is a failure too, never "no such session".
        var builder = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = "yanki_missing_" + Guid.NewGuid().ToString("N"), ConnectRetryCount = 0 };
        var missing = new SessionParts(builder.ConnectionString, o => o.LookupTimeoutMs = 10_000);
        missing.MarkPolled();
        await Assert.ThrowsAnyAsync<SqlException>(async () => await missing.AuthenticateAsync(token, CancellationToken.None));
    }

    [RequiresSqlServerFact]
    public async Task Use_moves_the_sliding_expiry_but_never_past_the_absolute_lifetime()
    {
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        Guid userId = (await fixture.CreateUsersAsync(1, "sliding-", ct))[0];
        IssuedSession session = await parts.IssueAsync(userId, ct);
        DateTime issuedAt = await SessionParts.SessionColumnAsync<DateTime>(fixture, session.SessionId, "issued_at", ct);
        await parts.Poller.PollOnceAsync(ct);

        // Used every 20 days: each use slides the expiry to now + 30 days, until day 90 caps it.
        for (int day = 20; day <= 80; day += 20)
        {
            parts.Clock.Advance(TimeSpan.FromDays(20));
            Assert.NotNull(await parts.AuthenticateAsync(session.Token, ct));
            Assert.Equal(1, await parts.Writer.FlushOnceAsync(ct));

            DateTime now = Truncate(parts.Clock.GetUtcNow().UtcDateTime);
            DateTime expected = day + 30 <= 90 ? now.AddDays(30) : issuedAt.AddDays(90);
            Assert.Equal(expected, await SessionParts.SessionColumnAsync<DateTime>(fixture, session.SessionId, "expires_at", ct));
            Assert.Equal(now, await SessionParts.SessionColumnAsync<DateTime>(fixture, session.SessionId, "last_seen_at", ct));
        }

        // Day 89: still valid, and use no longer extends it. Day 90: gone, however recently it was used.
        parts.Clock.Advance(TimeSpan.FromDays(9));
        Assert.NotNull(await parts.AuthenticateAsync(session.Token, ct));
        await parts.Writer.FlushOnceAsync(ct);
        Assert.Equal(issuedAt.AddDays(90), await SessionParts.SessionColumnAsync<DateTime>(fixture, session.SessionId, "expires_at", ct));
        parts.Clock.Advance(TimeSpan.FromDays(1));
        Assert.Null(await parts.AuthenticateAsync(session.Token, ct));

        // Not used for 30 days: the sliding window ends it.
        IssuedSession idle = await parts.IssueAsync(userId, ct);
        parts.Clock.Advance(TimeSpan.FromDays(30));
        Assert.Null(await parts.AuthenticateAsync(idle.Token, ct));
    }

    [RequiresSqlServerFact]
    public async Task The_last_seen_write_is_sparse_and_never_blocks_authentication()
    {
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        Guid userId = (await fixture.CreateUsersAsync(1, "sparse-", ct))[0];
        IssuedSession session = await parts.IssueAsync(userId, ct);
        await parts.Poller.PollOnceAsync(ct);

        // Within the write interval nothing is queued, however often the session is used.
        for (int i = 0; i < 5; i++)
        {
            Assert.NotNull(await parts.AuthenticateAsync(session.Token, ct));
        }

        Assert.False(parts.Activity.Reader.TryRead(out _));

        parts.Clock.Advance(parts.Options.LastSeenWriteInterval);

        // A writer holds the session row: the activity write will wait for it, authentication must not.
        await using SqlConnection blocker = await fixture.OpenAsync(ct);
        await using SqlTransaction transaction = (SqlTransaction)await blocker.BeginTransactionAsync(ct);
        await using (var hold = new SqlCommand("UPDATE sessions SET user_agent = user_agent WHERE id = @id;", blocker, transaction))
        {
            hold.Parameters.AddWithValue("@id", session.SessionId);
            await hold.ExecuteNonQueryAsync(ct);
        }

        var stopwatch = Stopwatch.StartNew();
        Assert.NotNull(await parts.AuthenticateAsync(session.Token, ct));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"Authentication waited {stopwatch.ElapsedMilliseconds} ms.");

        Task<int> write = parts.Writer.FlushOnceAsync(ct);
        await Task.Delay(200, ct);
        Assert.False(write.IsCompleted, "The activity write should be waiting for the row lock.");
        Assert.NotNull(await parts.AuthenticateAsync(session.Token, ct));

        await transaction.RollbackAsync(ct);
        Assert.Equal(1, await write);
    }

    [RequiresSqlServerFact]
    public async Task Sweep_deletes_only_sessions_that_ended_before_the_retention()
    {
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString, o => o.EndedSessionRetentionDays = 7);
        Guid userId = (await fixture.CreateUsersAsync(1, "sweep-", ct))[0];

        IssuedSession active = await parts.IssueAsync(userId, ct);
        IssuedSession oldExpired = await parts.IssueAsync(userId, ct);
        IssuedSession oldRevoked = await parts.IssueAsync(userId, ct);
        IssuedSession recentRevoked = await parts.IssueAsync(userId, ct);
        DateTime now = parts.Clock.GetUtcNow().UtcDateTime;

        await SessionParts.ExecuteAsync(fixture, "UPDATE sessions SET expires_at = @at WHERE id = @id;", ct,
            new SqlParameter("@at", System.Data.SqlDbType.DateTime2) { Value = now.AddDays(-8) },
            new SqlParameter("@id", oldExpired.SessionId));
        await SessionParts.ExecuteAsync(fixture, "UPDATE sessions SET revoked_at = @at WHERE id = @id;", ct,
            new SqlParameter("@at", System.Data.SqlDbType.DateTime2) { Value = now.AddDays(-8) },
            new SqlParameter("@id", oldRevoked.SessionId));
        Assert.True(await parts.Revoker.RevokeSessionAsync(recentRevoked.SessionId, SessionRevocationReason.SignOut, ct));

        Assert.True(await parts.Sweeper.SweepOnceAsync(ct) >= 2);

        Assert.Equal(1, await CountAsync(active.SessionId, ct));
        Assert.Equal(1, await CountAsync(recentRevoked.SessionId, ct));
        Assert.Equal(0, await CountAsync(oldExpired.SessionId, ct));
        Assert.Equal(0, await CountAsync(oldRevoked.SessionId, ct));
    }

    private Task<int> CountAsync(Guid sessionId, CancellationToken ct) =>
        fixture.ScalarAsync<int>("SELECT COUNT(*) FROM sessions WHERE id = @id;", ct, new SqlParameter("@id", sessionId));

    private async Task<DateTime[]> LastSeenAsync(IssuedSession[] sessions, CancellationToken ct)
    {
        var values = new DateTime[sessions.Length];
        for (int i = 0; i < sessions.Length; i++)
        {
            values[i] = await SessionParts.SessionColumnAsync<DateTime>(fixture, sessions[i].SessionId, "last_seen_at", ct);
        }

        return values;
    }

    private static DateTime Truncate(DateTime value) =>
        new(value.Ticks - (value.Ticks % TimeSpan.TicksPerMillisecond), value.Kind);
}
