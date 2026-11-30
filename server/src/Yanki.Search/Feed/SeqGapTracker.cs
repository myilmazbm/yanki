using Yanki.Data.Search;

namespace Yanki.Search.Feed;

/// <summary>
/// The repair path's detector (T9: gapless <c>seq</c> makes a missed row detectable). For each conversation the settle
/// read has seen, the highest seq seen and the seqs below it that have not been seen yet, each with the SQL time the gap
/// was found. Within a conversation seq order is commit order (the seq is taken under the conversation's lock), so every
/// seq below one the read saw was committed before that read ended. Once the settle window has passed that moment by a
/// margin, a seq still unseen has an id the cursor already passed: it was missed, and its range is read again.
/// </summary>
/// <remarks>Not thread-safe: one feed owns it. Bounded: at capacity, conversations without an open gap are forgotten
/// (least recently seen first); a forgotten conversation is learned again from its next message.</remarks>
public sealed class SeqGapTracker
{
    private readonly Dictionary<Guid, State> _states = [];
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

    /// <summary>
    /// The settle read saw <paramref name="seq"/> of <paramref name="conversationId"/>; <paramref name="readAt"/> is SQL
    /// Server's clock after that read.
    /// </summary>
    public void Observe(Guid conversationId, long seq, DateTime readAt)
    {
        if (!_states.TryGetValue(conversationId, out State? state))
        {
            MakeRoom();
            _states[conversationId] = new State { High = seq, LastSeen = readAt };
            return;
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
        }
    }

    /// <summary>
    /// Removes and returns the gaps found at or before <paramref name="foundBy"/>: the caller has read every id the
    /// window can hold up to a margin past that moment, so what is still unseen there was missed.
    /// </summary>
    public IReadOnlyList<SeqRange> TakeDue(DateTime foundBy)
    {
        if (_openGaps == 0)
        {
            return [];
        }

        var due = new List<SeqRange>();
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
                    due.Add(new SeqRange(conversationId, gaps[i].From, gaps[i].Through));
                    gaps.RemoveAt(i);
                    _openGaps--;
                }
            }
        }

        return due;
    }

    /// <summary>Held conversations last seen at or after <paramref name="since"/>, most recent first, at most <paramref name="max"/>.</summary>
    public IReadOnlyList<Guid> SeenSince(DateTime since, int max) =>
        [.. _states.Where(pair => pair.Value.LastSeen >= since)
            .OrderByDescending(pair => pair.Value.LastSeen)
            .Take(max)
            .Select(pair => pair.Key)];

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
        }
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

        // Forget the older half of the conversations that have nothing open: they are learned again from their next message.
        int target = _capacity / 2;
        foreach (Guid id in _states.Where(pair => pair.Value.Gaps is not { Count: > 0 })
                     .OrderBy(pair => pair.Value.LastSeen)
                     .Take(Math.Max(_states.Count - target, 1))
                     .Select(pair => pair.Key)
                     .ToList())
        {
            _states.Remove(id);
        }
    }

    private sealed class State
    {
        public long High;
        public DateTime LastSeen;
        public List<Gap>? Gaps;
    }

    private readonly record struct Gap(long From, long Through, DateTime FoundAt);
}

/// <summary>An open gap as it is persisted next to the index: unseen seqs of one conversation and when they were found (SQL clock).</summary>
public sealed record PersistedGap(Guid ConversationId, long From, long Through, DateTime FoundAt);
