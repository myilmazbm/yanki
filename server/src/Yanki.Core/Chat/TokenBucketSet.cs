using System.Collections.Concurrent;

namespace Yanki.Core.Chat;

/// <summary>
/// Token buckets keyed by user or conversation, in node memory (every chat budget is per node,
/// docs/protocol.md "Sınırlar ve hız"). A bucket starts full; a full bucket is the same as no bucket, so
/// full buckets are dropped by a periodic sweep and the set only holds keys that spent something recently.
/// Thread-safe.
/// </summary>
/// <remarks>
/// Public since M3 (m3-contracts-seams): the one token bucket of the server. The per-user buckets that live outside
/// <c>Yanki.Core</c> (the search bucket of m3-search-query, the client error bucket of m3-ops, in <c>Yanki.Server</c>)
/// use this type, so every bucket refills the same way as M2's budgets, and answer an empty bucket with
/// <c>Yanki.Server.Endpoints.Chat.ChatProblems.RateLimited(context, retryAfter)</c> (the one 429 body and
/// <c>Retry-After</c> header of the HTTP API).
/// </remarks>
/// <typeparam name="TKey">User or conversation id.</typeparam>
public sealed class TokenBucketSet<TKey>
    where TKey : notnull
{
    /// <summary>A sweep runs once per this many takes.</summary>
    private const int SweepEvery = 1024;

    private readonly ConcurrentDictionary<TKey, Bucket> _buckets = new();
    private readonly TimeProvider _time;
    private long _takes;

    /// <summary>Creates an empty set on <paramref name="time"/> (every bucket starts full).</summary>
    /// <param name="time">The clock; <see cref="TimeProvider.System"/> in production.</param>
    public TokenBucketSet(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    /// <summary>Number of buckets held (tests).</summary>
    internal int Count => _buckets.Count;

    /// <summary>
    /// Takes one token from <paramref name="key"/>'s bucket, refilled at <paramref name="ratePerSecond"/> up to
    /// <paramref name="burst"/>. False with the time until one token is available when the bucket is empty.
    /// The rate and burst may differ between calls (a conversation's budget follows its member count); the
    /// bucket refills with the rate of the current call.
    /// </summary>
    public bool TryTake(TKey key, double ratePerSecond, double burst, out TimeSpan retryAfter)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ratePerSecond);
        ArgumentOutOfRangeException.ThrowIfLessThan(burst, 1d);

        if (Interlocked.Increment(ref _takes) % SweepEvery == 0)
        {
            Sweep();
        }

        while (true)
        {
            Bucket bucket = _buckets.GetOrAdd(key, static (_, state) => new Bucket(state.Burst, state.Now), (Burst: burst, Now: _time.GetTimestamp()));
            lock (bucket)
            {
                if (bucket.Removed)
                {
                    continue;
                }

                bucket.Refill(_time, ratePerSecond, burst);
                if (bucket.Tokens >= 1d)
                {
                    bucket.Tokens -= 1d;
                    retryAfter = TimeSpan.Zero;
                    return true;
                }

                retryAfter = TimeSpan.FromSeconds((1d - bucket.Tokens) / ratePerSecond);
                return false;
            }
        }
    }

    /// <summary>
    /// Gives back a token taken by <see cref="TryTake"/> for a request that turned out not to spend the budget
    /// (a non-member's send, a creation that found an existing conversation). Never above the burst.
    /// </summary>
    public void Refund(TKey key, double ratePerSecond, double burst)
    {
        if (!_buckets.TryGetValue(key, out Bucket? bucket))
        {
            return; // swept: it is full already
        }

        lock (bucket)
        {
            if (bucket.Removed)
            {
                return;
            }

            bucket.Refill(_time, ratePerSecond, burst);
            bucket.Tokens = Math.Min(burst, bucket.Tokens + 1d);
        }
    }

    /// <summary>Drops every bucket that has refilled completely (indistinguishable from an absent one).</summary>
    internal void Sweep()
    {
        long now = _time.GetTimestamp();
        foreach (KeyValuePair<TKey, Bucket> entry in _buckets)
        {
            Bucket bucket = entry.Value;
            lock (bucket)
            {
                if (!bucket.Removed && bucket.IsFullAt(now, _time.TimestampFrequency))
                {
                    bucket.Removed = true;
                    _buckets.TryRemove(entry);
                }
            }
        }
    }

    private sealed class Bucket(double tokens, long timestamp)
    {
        public double Tokens { get; set; } = tokens;

        /// <summary>Set under the lock when the sweep removed it; a taker that still holds it looks again.</summary>
        public bool Removed { get; set; }

        private long _timestamp = timestamp;

        // The rate and burst of the last refill, so the sweep can tell whether the bucket is full by now.
        private double _rate;
        private double _burst = tokens;

        public void Refill(TimeProvider time, double ratePerSecond, double burst)
        {
            long now = time.GetTimestamp();
            double elapsed = Math.Max(0L, now - _timestamp) / (double)time.TimestampFrequency;
            Tokens = Math.Min(burst, Tokens + (elapsed * ratePerSecond));
            _timestamp = now;
            _rate = ratePerSecond;
            _burst = burst;
        }

        public bool IsFullAt(long now, long frequency)
        {
            if (Tokens >= _burst)
            {
                return true;
            }

            double elapsed = Math.Max(0L, now - _timestamp) / (double)frequency;
            return _rate > 0d && Tokens + (elapsed * _rate) >= _burst;
        }
    }
}
