using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Yanki.Core.Sessions;

namespace Yanki.Identity.Sessions;

/// <summary>
/// The node-local session cache, keyed by token hash. It only ever holds sessions that were valid
/// when read from SQL and is trusted only while the end poll keeps succeeding (decision K4): a
/// revoked or expired session leaves it before its connections are closed, and when the poll fails
/// for longer than <see cref="SessionOptions.CacheTrustWindow"/> every lookup goes to SQL again. The
/// cache starts empty and takes no entry before the first poll has succeeded: only from then on is
/// every revocation guaranteed to reach this node (<see cref="SessionAuthenticator"/> refuses to
/// look sessions up before that).
/// </summary>
internal sealed class SessionCache
{
    private readonly ConcurrentDictionary<TokenHash, CachedSession> _byToken = new();
    private readonly ConcurrentDictionary<Guid, TokenHash> _bySession = new();
    private readonly TimeProvider _timeProvider;
    private readonly SessionOptions _options;
    private long _epoch;
    private long _lastPollTimestamp;
    private int _pollSucceededOnce;

    public SessionCache(IOptions<SessionOptions> options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _timeProvider = timeProvider;
    }

    /// <summary>Number of cached sessions.</summary>
    public int Count => _byToken.Count;

    /// <summary>
    /// Changes whenever sessions are dropped. A lookup reads it before going to SQL and hands it to
    /// <see cref="Add"/>, which then refuses to keep an entry a concurrent drop may have missed.
    /// </summary>
    public long Epoch => Interlocked.Read(ref _epoch);

    /// <summary>
    /// Whether the end poll has succeeded at least once. Before that, revocations committed since the
    /// node started may never reach it, so no session is accepted from SQL or kept in the cache.
    /// </summary>
    public bool PollSucceededOnce => Volatile.Read(ref _pollSucceededOnce) != 0;

    /// <summary>
    /// Whether the end poll succeeded recently enough for cached entries to be used: the last
    /// successful poll <em>started</em> at most <see cref="SessionOptions.CacheTrustWindow"/> ago.
    /// </summary>
    public bool IsTrusted =>
        PollSucceededOnce &&
        _timeProvider.GetElapsedTime(Interlocked.Read(ref _lastPollTimestamp)) <= _options.CacheTrustWindow;

    /// <summary>
    /// The end poll calls this after every successful poll, with the <see cref="TimeProvider"/>
    /// timestamp taken just before the poll read SQL: its data is that old, not as old as its return.
    /// </summary>
    public void MarkPollSucceeded(long pollStartedTimestamp)
    {
        Interlocked.Exchange(ref _lastPollTimestamp, pollStartedTimestamp);
        Volatile.Write(ref _pollSucceededOnce, 1);
    }

    /// <summary>A cached session that may be used at <paramref name="now"/>, or null.</summary>
    public CachedSession? TryGet(TokenHash hash, DateTime now)
    {
        if (!_byToken.TryGetValue(hash, out CachedSession? entry))
        {
            return null;
        }

        if (now >= entry.ExpiresAt || now >= entry.CachedUntil)
        {
            Remove(hash, entry);
            return null;
        }

        return IsTrusted ? entry : null;
    }

    /// <summary>
    /// Caches a session read from SQL. <paramref name="epochBeforeLookup"/> is <see cref="Epoch"/>
    /// before that read: when sessions were dropped since, the entry is not kept, because the drop
    /// may have run between the read and this call and the session may be one of them.
    /// </summary>
    public void Add(TokenHash hash, CachedSession entry, long epochBeforeLookup)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!PollSucceededOnce || _byToken.Count >= _options.MaxCachedSessions)
        {
            return;
        }

        _byToken[hash] = entry;
        _bySession[entry.Principal.SessionId] = hash;

        // Pairs with the increment in Drop: either the drop sees this entry, or this sees the drop.
        Interlocked.MemoryBarrier();
        if (Interlocked.Read(ref _epoch) != epochBeforeLookup)
        {
            Remove(hash, entry);
        }
    }

    /// <summary>Removes ended sessions. Called before their connections are closed.</summary>
    public void Drop(IEnumerable<Guid> sessionIds)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        Interlocked.Increment(ref _epoch);
        foreach (Guid sessionId in sessionIds)
        {
            if (_bySession.TryRemove(sessionId, out TokenHash hash))
            {
                _byToken.TryRemove(hash, out _);
            }
        }
    }

    /// <summary>Removes entries that expired or outlived their cache lifetime.</summary>
    public int Prune(DateTime now)
    {
        int removed = 0;
        foreach (KeyValuePair<TokenHash, CachedSession> entry in _byToken)
        {
            if (now >= entry.Value.ExpiresAt || now >= entry.Value.CachedUntil)
            {
                Remove(entry.Key, entry.Value);
                removed++;
            }
        }

        return removed;
    }

    private void Remove(TokenHash hash, CachedSession entry)
    {
        if (_byToken.TryRemove(new KeyValuePair<TokenHash, CachedSession>(hash, entry)))
        {
            _bySession.TryRemove(new KeyValuePair<Guid, TokenHash>(entry.Principal.SessionId, hash));
        }
    }
}

/// <summary>One cached session.</summary>
internal sealed class CachedSession(SessionPrincipal principal, DateTime expiresAt, DateTime cachedUntil, DateTime lastSeenWritten)
{
    private long _lastSeenWrittenTicks = lastSeenWritten.Ticks;

    public SessionPrincipal Principal { get; } = principal;

    /// <summary>The session's expiry as SQL had it when it was read (sliding, never past the absolute one).</summary>
    public DateTime ExpiresAt { get; } = expiresAt;

    /// <summary>When the entry must be read from SQL again.</summary>
    public DateTime CachedUntil { get; } = cachedUntil;

    /// <summary>
    /// Claims the next activity write: true at most once per <paramref name="interval"/>, for one
    /// caller, so concurrent requests of one session queue one write.
    /// </summary>
    public bool TryClaimActivityWrite(DateTime now, TimeSpan interval)
    {
        long last = Interlocked.Read(ref _lastSeenWrittenTicks);
        return now.Ticks - last >= interval.Ticks &&
            Interlocked.CompareExchange(ref _lastSeenWrittenTicks, now.Ticks, last) == last;
    }
}
