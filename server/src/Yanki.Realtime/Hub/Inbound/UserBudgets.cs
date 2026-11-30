using System.Collections.Concurrent;
using Yanki.Realtime.Configuration;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>The per-user buckets of this node (docs/protocol.md "Sınırlar ve hız"); every budget here is per node.</summary>
internal enum UserBudget
{
    /// <summary><c>SendMessage</c> and <c>DeleteMessage</c>; M3 also <c>EditMessage</c>.</summary>
    Send,

    /// <summary><c>MarkRead</c>.</summary>
    MarkRead,

    /// <summary><c>Focus</c>.</summary>
    Focus,

    /// <summary><c>PresenceSubscribe</c>.</summary>
    Presence,

    /// <summary>Hellos that produce a replay plan.</summary>
    ReplayHello,

    /// <summary>M3 (T3): <c>AddReaction</c> and <c>RemoveReaction</c>; it does not spend the send budget.</summary>
    Reaction,
}

/// <summary>
/// A token bucket on <see cref="TimeProvider"/> timestamps. Not thread-safe: the owner
/// (<see cref="UserBudgets"/>) serialises access.
/// </summary>
internal sealed class TokenBucket(double ratePerSecond, double burst)
{
    private readonly double _burst = burst;
    private double _tokens = burst;
    private long _last = long.MinValue;

    public bool TryTake(long now, long frequency, out TimeSpan retryAfter)
    {
        Refill(now, frequency);
        if (_tokens >= 1)
        {
            _tokens -= 1;
            retryAfter = TimeSpan.Zero;
            return true;
        }

        retryAfter = TimeSpan.FromSeconds((1 - _tokens) / ratePerSecond);
        return false;
    }

    /// <summary>True when the bucket holds its full burst at <paramref name="now"/> (equivalent to a new bucket).</summary>
    public bool IsFull(long now, long frequency)
    {
        Refill(now, frequency);
        return _tokens >= _burst;
    }

    private void Refill(long now, long frequency)
    {
        if (_last != long.MinValue && now > _last)
        {
            _tokens = Math.Min(_burst, _tokens + ((now - _last) * ratePerSecond / frequency));
        }

        _last = now;
    }
}

/// <summary>The buckets of one user on this node, shared by all of that user's connections here.</summary>
internal sealed class UserBudgets
{
    private readonly Lock _gate = new();
    private readonly TokenBucket[] _buckets;

    public UserBudgets(Guid userId, RealtimeOptions options)
    {
        UserId = userId;
        _buckets =
        [
            new TokenBucket(options.UserSendPerSecond, options.UserSendBurst),
            new TokenBucket(options.UserMarkReadPerSecond, options.UserMarkReadBurst),
            new TokenBucket(options.UserFocusPerSecond, options.UserFocusBurst),
            new TokenBucket(options.UserPresenceSubscribePerSecond, options.UserPresenceSubscribeBurst),
            new TokenBucket(options.ReplayHellosPerMinute / 60.0, options.ReplayHelloBurst),
            new TokenBucket(options.UserReactionPerSecond, options.UserReactionBurst),
        ];
    }

    public Guid UserId { get; }

    /// <summary>Open authenticated connections of the user on this node (guarded by the lock).</summary>
    internal int Connections { get; private set; }

    /// <summary>Set once the registry dropped this entry; a new connection then takes a fresh one.</summary>
    internal bool Retired { get; private set; }

    public bool TryTake(UserBudget budget, TimeProvider time, out TimeSpan retryAfter)
    {
        lock (_gate)
        {
            return _buckets[(int)budget].TryTake(time.GetTimestamp(), time.TimestampFrequency, out retryAfter);
        }
    }

    internal bool TryAttach()
    {
        lock (_gate)
        {
            if (Retired)
            {
                return false;
            }

            Connections++;
            return true;
        }
    }

    internal void Detach()
    {
        lock (_gate)
        {
            Connections--;
        }
    }

    /// <summary>
    /// Retires the entry when no connection holds it and every bucket is full again: dropping it is then
    /// indistinguishable from keeping it, so reconnecting cannot be used to refill a bucket early.
    /// </summary>
    internal bool TryRetire(TimeProvider time)
    {
        lock (_gate)
        {
            if (Connections > 0)
            {
                return false;
            }

            long now = time.GetTimestamp();
            foreach (TokenBucket bucket in _buckets)
            {
                if (!bucket.IsFull(now, time.TimestampFrequency))
                {
                    return false;
                }
            }

            Retired = true;
            return true;
        }
    }
}

/// <summary>
/// The node's per-user budget entries. An entry lives while the user has a connection here or one of
/// its buckets is still refilling; idle, full entries are swept at most once a minute.
/// </summary>
internal sealed class UserBudgetRegistry(RealtimeOptions options, TimeProvider time)
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<Guid, UserBudgets> _entries = new();
    private long _lastSweep = time.GetTimestamp();
    private int _sweeping;

    public int Count => _entries.Count;

    public UserBudgets Attach(Guid userId)
    {
        while (true)
        {
            UserBudgets entry = _entries.GetOrAdd(userId, static (id, o) => new UserBudgets(id, o), options);
            if (entry.TryAttach())
            {
                return entry;
            }

            // Retired between the lookup and the attach: the sweep is removing it; take a fresh one.
            _entries.TryRemove(new KeyValuePair<Guid, UserBudgets>(userId, entry));
        }
    }

    public void Detach(UserBudgets entry)
    {
        entry.Detach();
        if (time.GetElapsedTime(Interlocked.Read(ref _lastSweep)) >= SweepInterval
            && Interlocked.Exchange(ref _sweeping, 1) == 0)
        {
            try
            {
                Interlocked.Exchange(ref _lastSweep, time.GetTimestamp());
                Sweep();
            }
            finally
            {
                Volatile.Write(ref _sweeping, 0);
            }
        }
    }

    internal void Sweep()
    {
        foreach (KeyValuePair<Guid, UserBudgets> pair in _entries)
        {
            if (pair.Value.TryRetire(time))
            {
                _entries.TryRemove(pair);
            }
        }
    }
}
