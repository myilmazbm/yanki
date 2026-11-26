using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Sessions;
using Yanki.Identity.Sessions;

namespace Yanki.UnitTests.Identity.Sessions;

/// <summary>
/// The node-local cache only ever answers for sessions that may still be used: never before the
/// end poll has succeeded, never after its trust window, never past an entry's expiry, and never for
/// a session dropped while its lookup was running.
/// </summary>
public sealed class SessionCacheTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));
    private readonly SessionOptions _options = new();

    [Fact]
    public void A_session_dropped_while_its_lookup_ran_is_not_kept()
    {
        SessionCache cache = Trusted();
        (TokenHash hash, CachedSession entry) = Entry();

        long epoch = cache.Epoch;
        // The end poll reports the session between the SQL read and the insert.
        cache.Drop([entry.Principal.SessionId]);
        cache.Add(hash, entry, epoch);

        Assert.Null(cache.TryGet(hash, Now));
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void A_cached_session_is_dropped_by_id_and_answered_only_while_trusted_and_unexpired()
    {
        SessionCache cache = new(Options.Create(_options), _clock);
        (TokenHash hash, CachedSession entry) = Entry(expiresIn: TimeSpan.FromMinutes(30));

        // Before the first successful poll nothing is kept.
        cache.Add(hash, entry, cache.Epoch);
        Assert.Equal(0, cache.Count);
        cache.MarkPollSucceeded(_clock.GetTimestamp());
        cache.Add(hash, entry, cache.Epoch);
        Assert.Same(entry, cache.TryGet(hash, Now));

        _clock.Advance(_options.CacheTrustWindow + TimeSpan.FromMilliseconds(1));
        Assert.Null(cache.TryGet(hash, Now));
        cache.MarkPollSucceeded(_clock.GetTimestamp());
        Assert.Same(entry, cache.TryGet(hash, Now));

        _clock.Advance(_options.CacheEntryLifetime);
        cache.MarkPollSucceeded(_clock.GetTimestamp());
        Assert.Null(cache.TryGet(hash, Now));
        Assert.Equal(0, cache.Count);

        (TokenHash other, CachedSession otherEntry) = Entry();
        cache.Add(other, otherEntry, cache.Epoch);
        cache.Drop([otherEntry.Principal.SessionId]);
        Assert.Null(cache.TryGet(other, Now));
    }

    [Fact]
    public void Trust_is_measured_from_the_start_of_the_last_successful_poll_not_its_end()
    {
        SessionCache cache = new(Options.Create(_options), _clock);
        (TokenHash hash, CachedSession entry) = Entry();
        cache.MarkPollSucceeded(_clock.GetTimestamp());
        cache.Add(hash, entry, cache.Epoch);

        // A slow poll: it read SQL at its start and returned most of a trust window later.
        long started = _clock.GetTimestamp();
        _clock.Advance(_options.CacheTrustWindow - TimeSpan.FromMilliseconds(100));
        cache.MarkPollSucceeded(started);
        Assert.Same(entry, cache.TryGet(hash, Now));

        // Its data is now older than the window, however recently it returned.
        _clock.Advance(TimeSpan.FromMilliseconds(101));
        Assert.Null(cache.TryGet(hash, Now));
    }

    [Fact]
    public void Ended_sessions_cannot_be_swept_before_other_nodes_have_polled_them()
    {
        Assert.False(IsValid(new SessionOptions { EndedSessionRetentionDays = 0 }));
        Assert.True(IsValid(new SessionOptions { EndedSessionRetentionDays = 1 }));

        static bool IsValid(SessionOptions options) =>
            Validator.TryValidateObject(options, new ValidationContext(options), [], validateAllProperties: true);
    }

    [Fact]
    public void Records_with_personal_data_print_only_ids_and_state()
    {
        Guid sessionId = Guid.CreateVersion7();
        Guid userId = Guid.CreateVersion7();
        var response = new CurrentSessionResponse(sessionId, userId, "corp.example", "Secret Name", IsOrgAdmin: true);
        var row = new ActiveSessionRow(sessionId, userId, null, Now, Now, Now, "corp.example", "Secret Name", IsOrgAdmin: true);

        foreach (string printed in new[] { response.ToString(), row.ToString() })
        {
            Assert.Contains(sessionId.ToString(), printed, StringComparison.Ordinal);
            Assert.DoesNotContain("Secret Name", printed, StringComparison.Ordinal);
            Assert.DoesNotContain("corp.example", printed, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Only_one_caller_per_interval_claims_the_activity_write()
    {
        (_, CachedSession entry) = Entry();
        TimeSpan interval = _options.LastSeenWriteInterval;

        Assert.False(entry.TryClaimActivityWrite(Now, interval));
        _clock.Advance(interval);
        Assert.True(entry.TryClaimActivityWrite(Now, interval));
        Assert.False(entry.TryClaimActivityWrite(Now, interval));
    }

    [Fact]
    public void Only_the_exact_issued_token_shape_is_hashed()
    {
        string token = SessionToken.Create();
        Assert.Equal(SessionToken.EncodedLength, token.Length);
        Assert.True(SessionToken.TryHash(token, out TokenHash first));
        Assert.True(SessionToken.TryHash(token, out TokenHash again));
        Assert.Equal(first, again);
        Assert.DoesNotContain(first.ToStoredForm(), first.ToString(), StringComparison.Ordinal);

        Assert.False(SessionToken.TryHash(null, out _));
        Assert.False(SessionToken.TryHash(token[..^1] + "=", out _));
        Assert.False(SessionToken.TryHash(token[..^1] + "B", out _));
        Assert.False(SessionToken.TryHash(token + "A", out _));
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private SessionCache Trusted()
    {
        var cache = new SessionCache(Options.Create(_options), _clock);
        cache.MarkPollSucceeded(_clock.GetTimestamp());
        return cache;
    }

    private (TokenHash Hash, CachedSession Entry) Entry(TimeSpan? expiresIn = null)
    {
        Assert.True(SessionToken.TryHash(SessionToken.Create(), out TokenHash hash));
        var principal = new SessionPrincipal(Guid.CreateVersion7(), Guid.CreateVersion7(), "yanki.test", null, "u", false);
        return (hash, new CachedSession(principal, Now + (expiresIn ?? TimeSpan.FromDays(1)), Now + _options.CacheEntryLifetime, Now));
    }
}
