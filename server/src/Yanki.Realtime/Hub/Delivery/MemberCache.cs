using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Conversations;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Diagnostics;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>
/// The node's member cache (<see cref="IConversationMembership"/>, plan T4, T5): one entry per conversation,
/// loaded from one statement (<c>IConversationReader.ReadMembersAsync</c>), reloaded only when a greater
/// <c>members_rev</c> is known or the entry outlived <c>MemberCacheLifetimeMs</c>. Concurrent readers of one
/// conversation share one load; a loaded value never replaces a higher version.
/// </summary>
/// <remarks>
/// Not-found results are not cached (a stream of random ids must not fill memory). Entries nobody read for
/// two lifetimes are evicted by <see cref="Sweep"/>.
/// </remarks>
internal sealed class MemberCache : IConversationMembership
{
    /// <summary>A caller asking for a version newer than the shared load returned joins at most this many loads.</summary>
    private const int MaxLoadsPerCall = 2;

    /// <summary>A load at least this long (ms) is logged once (event 1108): the conversation's later events waited behind it.</summary>
    private const double SlowLoadMs = 250;

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();
    private readonly DeliveryReaders _readers;
    private readonly DeliveryMetrics _metrics;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _lifetime;
    private readonly ILogger _logger;

    public MemberCache(DeliveryReaders readers, DeliveryMetrics metrics, TimeProvider timeProvider, IOptions<RealtimeOptions> options, ILogger<MemberCache>? logger = null)
    {
        _readers = readers;
        _metrics = metrics;
        _timeProvider = timeProvider;
        _lifetime = options.Value.MemberCacheLifetime;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>Entries held (tests and diagnostics).</summary>
    public int Count => _entries.Count;

    /// <inheritdoc />
    public ValueTask<ConversationMembership?> GetAsync(Guid conversationId, CancellationToken cancellationToken) =>
        GetAtLeastAsync(conversationId, 0, cancellationToken);

    /// <inheritdoc />
    public ValueTask<ConversationMembership?> GetAtLeastAsync(Guid conversationId, long minMembersRev, CancellationToken cancellationToken)
    {
        Entry entry = _entries.GetOrAdd(conversationId, static _ => new Entry());
        DateTimeOffset now = _timeProvider.GetUtcNow();
        string trigger;
        lock (entry.Gate)
        {
            entry.LastUsed = now;
            ConversationMembership? value = entry.Value;
            if (value is null)
            {
                trigger = DeliveryMetrics.Values.Miss;
            }
            else if (now - value.LoadedAt >= _lifetime)
            {
                trigger = DeliveryMetrics.Values.Expired;
            }
            else if (value.MembersRev < minMembersRev)
            {
                trigger = DeliveryMetrics.Values.MembersRev;
            }
            else if (value.MembersRev < entry.KnownRev)
            {
                trigger = DeliveryMetrics.Values.Hint;
            }
            else
            {
                return ValueTask.FromResult<ConversationMembership?>(value);
            }
        }

        return LoadAsync(conversationId, entry, minMembersRev, trigger, cancellationToken);
    }

    /// <inheritdoc />
    public void Invalidate(Guid conversationId, long membersRev)
    {
        if (_entries.TryGetValue(conversationId, out Entry? entry))
        {
            lock (entry.Gate)
            {
                entry.KnownRev = Math.Max(entry.KnownRev, membersRev);
            }
        }
    }

    /// <inheritdoc />
    public ConversationMembership? TryGetCached(Guid conversationId)
    {
        if (!_entries.TryGetValue(conversationId, out Entry? entry))
        {
            return null;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (entry.Gate)
        {
            // Not a use: an entry only the send path reads still ages out and is swept.
            return entry.Value is { } value && now - value.LoadedAt < _lifetime ? value : null;
        }
    }

    /// <summary>The cached snapshot whatever its age (the last resort when a load fails); null when none.</summary>
    public ConversationMembership? Peek(Guid conversationId)
    {
        if (_entries.TryGetValue(conversationId, out Entry? entry))
        {
            lock (entry.Gate)
            {
                return entry.Value;
            }
        }

        return null;
    }

    /// <summary>Drops entries nobody read for two lifetimes and that are not loading.</summary>
    public void Sweep()
    {
        DateTimeOffset cutoff = _timeProvider.GetUtcNow() - (2 * _lifetime);
        foreach (KeyValuePair<Guid, Entry> pair in _entries)
        {
            Entry entry = pair.Value;
            bool idle;
            lock (entry.Gate)
            {
                idle = entry.Loading is null && entry.LastUsed < cutoff;
            }

            if (idle)
            {
                _entries.TryRemove(pair);
            }
        }
    }

    private async ValueTask<ConversationMembership?> LoadAsync(Guid conversationId, Entry entry, long minMembersRev, string trigger, CancellationToken cancellationToken)
    {
        ConversationMembership? result = null;
        for (int attempt = 0; attempt < MaxLoadsPerCall; attempt++)
        {
            Task<ConversationMembership?> load;
            lock (entry.Gate)
            {
                if (entry.Loading is null)
                {
                    _metrics.MemberCacheLoad(trigger);
                    entry.Loading = LoadCoreAsync(conversationId, entry, trigger);
                }

                load = entry.Loading;
            }

            result = await load.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (result is null || result.MembersRev >= minMembersRev)
            {
                return result;
            }

            // The shared load began before the write this caller knows of committed: load once more.
            trigger = DeliveryMetrics.Values.MembersRev;
        }

        return result;
    }

    private async Task<ConversationMembership?> LoadCoreAsync(Guid conversationId, Entry entry, string trigger)
    {
        // Yield first so the entry lock is released before the reader runs, whatever it does synchronously.
        await Task.Yield();
        long started = _timeProvider.GetTimestamp();
        try
        {
            // A shared load is not cancelled by one waiter; the reader's own command timeout bounds it.
            ConversationMembersSnapshot? snapshot = await _readers.Conversations
                .ReadMembersAsync(conversationId, CancellationToken.None).ConfigureAwait(false);
            DateTimeOffset loadedAt = _timeProvider.GetUtcNow();
            double ms = _timeProvider.GetElapsedTime(started).TotalMilliseconds;
            _metrics.MemberLoadFinished(trigger, ms);
            if (ms >= SlowLoadMs)
            {
                DeliveryLog.SlowMemberLoad(_logger, ms, trigger, snapshot?.Members.Count ?? 0);
            }

            lock (entry.Gate)
            {
                entry.Loading = null;
                if (snapshot is null)
                {
                    entry.Value = null;
                    _entries.TryRemove(new KeyValuePair<Guid, Entry>(conversationId, entry));
                    return null;
                }

                if (entry.Value is null || snapshot.MembersRev >= entry.Value.MembersRev)
                {
                    entry.Value = new ConversationMembership(snapshot, loadedAt);
                }

                return entry.Value;
            }
        }
        catch
        {
            lock (entry.Gate)
            {
                entry.Loading = null;
            }

            throw;
        }
    }

    private sealed class Entry
    {
        public Lock Gate { get; } = new();

        public ConversationMembership? Value { get; set; }

        /// <summary>The highest version a hint announced.</summary>
        public long KnownRev { get; set; }

        public Task<ConversationMembership?>? Loading { get; set; }

        public DateTimeOffset LastUsed { get; set; }
    }
}
