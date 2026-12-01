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
/// <para><b>What is searchable</b> (P20 (es)). The feed also observes the rows its eager read (and its recheck) applied, so
/// the highest seq is the highest seq applied (by any read) and a gap holds only seqs no read has applied yet. A
/// conversation's published value is that highest seq with its open gaps (<see cref="TakeSearchable"/>): every seq up to
/// it outside the gaps is in the index. A gap hides only its own seqs, never the newer ones, and only until a read applies
/// them or the repair takes the gap (<see cref="TakeDue"/>; a seq the repair finds no row for gets a seq placeholder).</para>
/// <para><b>After a restart</b> (<see cref="Restore"/>). A persisted gap does not say how high its conversation's seqs went:
/// the restored highest seq is the gap's top, below the real one, so the first seq a read applies above it would open a
/// gap over seqs the index already holds, and the persisted list can also hold gaps whose repair the index already has.
/// A restored conversation therefore publishes nothing (a request bounds it by its own last seq and assumes no gap; a
/// gap seq is absent from the reader, so it stays invisible either way, only the count is slower) until
/// <see cref="ReleaseRestored"/>: the feed calls it once its settle read has caught up, past the committed cursor, by
/// which time the start replay has taught the tracker those conversations' real highest seqs and filled what it holds.</para>
/// </remarks>
public sealed class SeqGapTracker
{
    private readonly Dictionary<Guid, State> _states = [];
    private readonly Dictionary<Guid, long> _dropped = [];
    private readonly HashSet<Guid> _changed = [];
    private readonly HashSet<Guid> _held = [];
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

    /// <summary>A conversation's published value changed since the last <see cref="TakeSearchable"/>.</summary>
    public bool HasChanged => _changed.Count > 0;

    /// <summary>Restored conversations still wait for <see cref="ReleaseRestored"/> before they publish.</summary>
    public bool HoldsRestored => _held.Count > 0;

    /// <summary>
    /// The value of every conversation whose value may have changed since the last call: its highest seq and its open
    /// gaps. A conversation dropped meanwhile gives its kept highest seq (it had no gap), or null (withdrawn) when even that
    /// was dropped. A restored conversation not yet released gives nothing (it was never published).
    /// </summary>
    internal IReadOnlyList<SearchableUpdate> TakeSearchable()
    {
        if (_changed.Count == 0)
        {
            return [];
        }

        var values = new List<SearchableUpdate>(_changed.Count);
        foreach (Guid conversationId in _changed)
        {
            if (_held.Contains(conversationId))
            {
                continue; // published at ReleaseRestored
            }

            SearchableSeqs? value = _states.TryGetValue(conversationId, out State? state) ? Value(state)
                : _dropped.TryGetValue(conversationId, out long high) ? new SearchableSeqs(high)
                : null;
            values.Add(new SearchableUpdate(conversationId, value));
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
            _ = RemoveSeq(state, seq);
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
    /// A path that does not observe (the change feed) applied <paramref name="seq"/> of <paramref name="conversationId"/>:
    /// if an open gap holds it, the seq is filled. Nothing else changes (a seq above the highest is left to the reads that
    /// observe).
    /// </summary>
    public void Filled(Guid conversationId, long seq)
    {
        if (_states.TryGetValue(conversationId, out State? state) && seq <= state.High && RemoveSeq(state, seq))
        {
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

    /// <summary>
    /// Restores gaps persisted by <see cref="Snapshot"/> (after a restart). Their conversations publish nothing until
    /// <see cref="ReleaseRestored"/> (see the remarks).
    /// </summary>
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
            _held.Add(gap.ConversationId);
        }
    }

    /// <summary>
    /// The start replay has passed the committed cursor: the restored conversations publish from the next
    /// <see cref="TakeSearchable"/> on, with the highest seqs the replay taught the tracker.
    /// </summary>
    public void ReleaseRestored()
    {
        _changed.UnionWith(_held);
        _held.Clear();
    }

    private static SearchableSeqs Value(State state)
    {
        if (state.Gaps is not { Count: > 0 } gaps)
        {
            return new SearchableSeqs(state.High);
        }

        // Ascending pairs; the tracker's gaps are disjoint (a seq is removed from the one gap that holds it).
        var sorted = new List<Gap>(gaps);
        sorted.Sort(static (a, b) => a.From.CompareTo(b.From));
        long[] pairs = new long[2 * sorted.Count];
        for (int i = 0; i < sorted.Count; i++)
        {
            pairs[2 * i] = sorted[i].From;
            pairs[(2 * i) + 1] = sorted[i].Through;
        }

        return new SearchableSeqs(state.High, pairs);
    }

    private void AddGap(State state, long from, long through, DateTime foundAt)
    {
        (state.Gaps ??= []).Add(new Gap(from, through, foundAt));
        _openGaps++;
    }

    private bool RemoveSeq(State state, long seq)
    {
        if (state.Gaps is not { Count: > 0 } gaps)
        {
            return false;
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

            return true;
        }

        return false;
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
            // Forgotten: their published values are withdrawn at the next TakeSearchable (null), so the handle's map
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
