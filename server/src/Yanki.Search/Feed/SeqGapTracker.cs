using Yanki.Search.Index;

namespace Yanki.Search.Feed;

/// <summary>
/// The repair path's detector (T9: gapless <c>seq</c> makes a missed row detectable). For each conversation the settle
/// read has seen, the highest seq seen and the seqs below it that have not been seen yet, each with the SQL time the gap
/// was found. Within a conversation seq order is commit order (the seq is taken under the conversation's lock), so every
/// seq below one the read saw was committed before that read ended. Once the settle window has passed that moment by a
/// margin, a seq still unseen has an id the cursor already passed: it was missed, and its range is read again.
/// </summary>
/// <remarks>
/// <para>Not thread-safe: one feed owns it. Bounded: at capacity, conversations without an open gap are dropped
/// (least recently seen first), but their highest seq is kept in a compact map (as many entries as the capacity), so a
/// conversation seen again resumes from it and a seq it missed meanwhile is still found. A new feed starts with an empty
/// tracker: it replays a window behind its committed cursor (<see cref="SearchFeedSettings.StartReplay"/>), which applies
/// the window's rows again and teaches the tracker their conversations' highest seqs.</para>
/// <para><b>Searchable-through</b> (P20 (ea)). The feed also observes the rows its eager read applied, so the highest seq
/// is the highest seq applied (by any read) and a gap holds only seqs no read has applied yet. A conversation's value is
/// then the highest seq below its lowest open gap (<see cref="TakeSearchable"/>): every seq the feed applied up to it is
/// in the index, nothing known to be missing is under it. A gap never holds a value down for good: a repair removes it
/// (<see cref="TakeDue"/>) whether or not the read found the row.</para>
/// </remarks>
public sealed class SeqGapTracker
{
    private readonly Dictionary<Guid, State> _states = [];
    private readonly Dictionary<Guid, long> _dropped = [];
    private readonly HashSet<Guid> _changed = [];
    private readonly int _capacity;
    private int _openGaps;

    /// <summary>Creates a tracker that holds at most <paramref name="capacity"/> conversations without an open gap.</summary>
    public SeqGapTracker(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 16);
        _capacity = capacity;
    }

    /// <summary>Conversations held.</summary>
    public int Count => _states.Count;

    /// <summary>Open gaps (ranges of unseen seqs).</summary>
    public int OpenGaps => _openGaps;

    /// <summary>A conversation's searchable-through value changed since the last <see cref="TakeSearchable"/>.</summary>
    public bool HasChanged => _changed.Count > 0;

    /// <summary>
    /// The searchable-through value of every conversation whose value may have changed since the last call: its highest
    /// seq below its lowest open gap, or its highest seq without one. A conversation dropped meanwhile gives its kept
    /// highest seq (it had no gap), or <see cref="SearchableThroughMap.Unknown"/> when even that was dropped.
    /// </summary>
    internal IReadOnlyList<SearchableThrough> TakeSearchable()
    {
        if (_changed.Count == 0)
        {
            return [];
        }

        var values = new List<SearchableThrough>(_changed.Count);
        foreach (Guid conversationId in _changed)
        {
            long value = _states.TryGetValue(conversationId, out State? state) ? Through(state)
                : _dropped.TryGetValue(conversationId, out long high) ? high
                : SearchableThroughMap.Unknown;
            values.Add(new SearchableThrough(conversationId, value));
        }

        _changed.Clear();
        return values;
    }

    /// <summary>Forgets which values changed (a feed whose index publishes none).</summary>
    public void ClearChanged() => _changed.Clear();

    /// <summary>
    /// The settle read saw <paramref name="seq"/> of <paramref name="conversationId"/>; <paramref name="readAt"/> is SQL
    /// Server's clock after that read.
    /// </summary>
    public void Observe(Guid conversationId, long seq, DateTime readAt)
    {
        _changed.Add(conversationId);
        if (!_states.TryGetValue(conversationId, out State? state))
        {
            MakeRoom();
            if (!_dropped.Remove(conversationId, out long high))
            {
                _states[conversationId] = new State { High = seq, LastSeen = readAt };
                return;
            }

            // Seen before it was dropped: resume from its highest seq, so a seq missed meanwhile opens a gap.
            state = new State { High = high, LastSeen = readAt };
            _states[conversationId] = state;
        }

        if (readAt > state.LastSeen)
        {
            state.LastSeen = readAt;
        }

        if (seq > state.High + 1)
        {
            AddGap(state, state.High + 1, seq - 1, readAt);
            state.High = seq;
        }
        else if (seq == state.High + 1)
        {
            state.High = seq;
        }
        else
        {
            RemoveSeq(state, seq);
        }
    }

    /// <summary>
    /// The tail audit read <paramref name="lastSeq"/> (<c>conversations.last_seq</c>) of a held conversation: seqs above the
    /// highest one seen are committed and must arrive; they are tracked like a gap found at <paramref name="readAt"/>.
    /// </summary>
    public void ObserveLastSeq(Guid conversationId, long lastSeq, DateTime readAt)
    {
        if (_states.TryGetValue(conversationId, out State? state) && lastSeq > state.High)
        {
            AddGap(state, state.High + 1, lastSeq, readAt);
            state.High = lastSeq;
            _changed.Add(conversationId);
        }
    }

    /// <summary>
    /// Removes and returns the gaps found at or before <paramref name="foundBy"/>: the caller has read every id the
    /// window can hold up to a margin past that moment, so what is still unseen there was missed.
    /// </summary>
    public IReadOnlyList<PersistedGap> TakeDue(DateTime foundBy)
    {
        if (_openGaps == 0)
        {
            return [];
        }

        var due = new List<PersistedGap>();
        foreach ((Guid conversationId, State state) in _states)
        {
            if (state.Gaps is not { Count: > 0 } gaps)
            {
                continue;
            }

            for (int i = gaps.Count - 1; i >= 0; i--)
            {
                if (gaps[i].FoundAt <= foundBy)
                {
                    due.Add(new PersistedGap(conversationId, gaps[i].From, gaps[i].Through, gaps[i].FoundAt));
                    gaps.RemoveAt(i);
                    _openGaps--;
                    _changed.Add(conversationId);
                }
            }
        }

        return due;
    }

    /// <summary>
    /// The next conversations for the tail audit: held conversations last seen at or after <paramref name="since"/>, the
    /// ones audited longest ago (never audited first), at most <paramref name="max"/>; they are marked audited at
    /// <paramref name="now"/>. The audit thus rotates through every recently active conversation instead of always
    /// reading the most recent ones: with N such conversations each is audited at least every ceil(N / max) audits.
    /// </summary>
    public IReadOnlyList<Guid> TakeForAudit(DateTime since, int max, DateTime now)
    {
        List<KeyValuePair<Guid, State>> next = [.. _states.Where(pair => pair.Value.LastSeen >= since)
            .OrderBy(pair => pair.Value.AuditedAt)
            .Take(max)];
        foreach ((_, State state) in next)
        {
            state.AuditedAt = now;
        }

        return [.. next.Select(pair => pair.Key)];
    }

    /// <summary>The open gaps, to persist next to the index.</summary>
    public IReadOnlyList<PersistedGap> Snapshot() =>
        [.. _states.Where(pair => pair.Value.Gaps is { Count: > 0 })
            .SelectMany(pair => pair.Value.Gaps!.Select(gap => new PersistedGap(pair.Key, gap.From, gap.Through, gap.FoundAt)))];

    /// <summary>Restores gaps persisted by <see cref="Snapshot"/> (after a restart).</summary>
    public void Restore(IEnumerable<PersistedGap> gaps)
    {
        ArgumentNullException.ThrowIfNull(gaps);
        foreach (PersistedGap gap in gaps)
        {
            if (gap.Through < gap.From)
            {
                continue;
            }

            if (!_states.TryGetValue(gap.ConversationId, out State? state))
            {
                state = new State { High = gap.Through, LastSeen = gap.FoundAt };
                _states[gap.ConversationId] = state;
            }

            state.High = Math.Max(state.High, gap.Through);
            AddGap(state, gap.From, gap.Through, gap.FoundAt);
            _changed.Add(gap.ConversationId);
        }
    }

    private static long Through(State state)
    {
        long through = state.High;
        if (state.Gaps is { Count: > 0 } gaps)
        {
            foreach (Gap gap in gaps)
            {
                through = Math.Min(through, gap.From - 1);
            }
        }

        return through;
    }

    private void AddGap(State state, long from, long through, DateTime foundAt)
    {
        (state.Gaps ??= []).Add(new Gap(from, through, foundAt));
        _openGaps++;
    }

    private void RemoveSeq(State state, long seq)
    {
        if (state.Gaps is not { Count: > 0 } gaps)
        {
            return;
        }

        for (int i = 0; i < gaps.Count; i++)
        {
            Gap gap = gaps[i];
            if (seq < gap.From || seq > gap.Through)
            {
                continue;
            }

            gaps.RemoveAt(i);
            _openGaps--;
            if (gap.From < seq)
            {
                gaps.Add(gap with { Through = seq - 1 });
                _openGaps++;
            }

            if (seq < gap.Through)
            {
                gaps.Add(gap with { From = seq + 1 });
                _openGaps++;
            }

            return;
        }
    }

    private void MakeRoom()
    {
        if (_states.Count < _capacity)
        {
            return;
        }

        // Drop the older half of the conversations that have nothing open, keeping only their highest seq. When that map is
        // full too, it is emptied: a conversation then is learned again from its next message (the tail audit and the
        // next restart's seeding still cover what was recently active).
        int target = _capacity / 2;
        List<KeyValuePair<Guid, State>> drop = [.. _states.Where(pair => pair.Value.Gaps is not { Count: > 0 })
            .OrderBy(pair => pair.Value.LastSeen)
            .Take(Math.Max(_states.Count - target, 1))];
        if (_dropped.Count + drop.Count > _capacity)
        {
            // Forgotten: their published values are withdrawn at the next TakeSearchable (Unknown), so the handle's map
            // stays as bounded as this tracker. A forgotten conversation had no open gap, so the index holds every seq
            // the feed was given for it and the request's last seq is a correct bound for it.
            foreach (Guid id in _dropped.Keys)
            {
                _changed.Add(id);
            }

            _dropped.Clear();
        }

        foreach ((Guid id, State state) in drop)
        {
            _states.Remove(id);
            _dropped[id] = state.High;
        }
    }

    private sealed class State
    {
        public long High;
        public DateTime LastSeen;
        public DateTime AuditedAt;
        public List<Gap>? Gaps;
    }

    private readonly record struct Gap(long From, long Through, DateTime FoundAt);
}

/// <summary>An open gap as it is persisted next to the index: unseen seqs of one conversation and when they were found (SQL clock).</summary>
public sealed record PersistedGap(Guid ConversationId, long From, long Through, DateTime FoundAt);
