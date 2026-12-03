namespace Yanki.Search.Query;

/// <summary>
/// A result's place in the order (K9 (a)): newest day first; within a day exact matches, then stemmed ones, then
/// typo-tolerant ones; within those newest first; the message id breaks the last tie, so the order is total and a
/// cursor names one place in it. A day is a UTC calendar day: the request carries no time zone (K9 box, P20 (x)); for
/// users in UTC+3, 00:00-03:00 local time ranks with the previous day. Another day definition changes the order and
/// therefore needs a new cursor version.
/// </summary>
/// <param name="Ticks">Creation time, UTC ticks.</param>
/// <param name="Class">0 exact, 1 stemmed, 2 typo-tolerant (<see cref="MatchClass"/>).</param>
/// <param name="IdHigh">The message id's first half.</param>
/// <param name="IdLow">The message id's second half.</param>
internal readonly record struct ResultKey(long Ticks, int Class, long IdHigh, long IdLow)
{
    /// <summary>The day of <see cref="Ticks"/>.</summary>
    public long Day => Ticks / TimeSpan.TicksPerDay;

    /// <summary>
    /// The best key any document with a time at most <paramref name="ticks"/> can have: what the early stop compares the
    /// collected k-th result with.
    /// </summary>
    public static ResultKey BestAt(long ticks) => new(ticks, MatchClass.Exact, long.MaxValue, long.MaxValue);

    /// <summary>Negative when <paramref name="a"/> comes before <paramref name="b"/> in the result order.</summary>
    public static int Compare(in ResultKey a, in ResultKey b)
    {
        int c = b.Day.CompareTo(a.Day);
        if (c != 0)
        {
            return c;
        }

        c = a.Class.CompareTo(b.Class);
        if (c != 0)
        {
            return c;
        }

        c = b.Ticks.CompareTo(a.Ticks);
        if (c != 0)
        {
            return c;
        }

        c = b.IdHigh.CompareTo(a.IdHigh);
        return c != 0 ? c : b.IdLow.CompareTo(a.IdLow);
    }
}

/// <summary>How a document matched the text (the second key of <see cref="ResultKey"/>).</summary>
internal static class MatchClass
{
    /// <summary>Every clause matched in its exact (folded) form.</summary>
    public const int Exact = 0;

    /// <summary>Every clause matched, at least one only by its stem.</summary>
    public const int Stemmed = 1;

    /// <summary>Every clause matched, at least one only by a typo-tolerant expansion.</summary>
    public const int Typo = 2;

    /// <summary>A clause did not match.</summary>
    public const int None = -1;
}

/// <summary>The best <c>capacity</c> results seen, in result order. Small (at most 51); insertion by binary search.</summary>
internal sealed class TopResults(int capacity)
{
    private readonly List<Collected> _items = new(capacity + 1);

    /// <summary>The collector holds <c>capacity</c> results: from now on only better ones enter.</summary>
    public bool Full => _items.Count == capacity;

    /// <summary>The worst result held (valid when <see cref="Full"/>).</summary>
    public ResultKey Worst => _items[^1].Key;

    /// <summary>The results in order.</summary>
    public IReadOnlyList<Collected> Items => _items;

    /// <summary>A copy holding the same results (a walk of one segment on another thread starts from it).</summary>
    public TopResults Copy()
    {
        var copy = new TopResults(capacity);
        copy._items.AddRange(_items);
        return copy;
    }

    /// <summary>True when nothing that could still enter is as good as <paramref name="bound"/> or better.</summary>
    public bool Beats(in ResultKey bound) => Full && ResultKey.Compare(Worst, bound) < 0;

    /// <summary>
    /// Offers a result. A document already held (same segment and doc id) is not added again: the walk may offer one
    /// document twice when two scans of a window run side by side (m3-search-skew).
    /// </summary>
    public void Offer(in Collected item)
    {
        if (Full && ResultKey.Compare(item.Key, Worst) >= 0)
        {
            return;
        }

        int lo = 0;
        int hi = _items.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (ResultKey.Compare(_items[mid].Key, item.Key) < 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        for (int same = lo; same < _items.Count && ResultKey.Compare(_items[same].Key, item.Key) == 0; same++)
        {
            if (_items[same].Leaf == item.Leaf && _items[same].Doc == item.Doc)
            {
                return;
            }
        }

        _items.Insert(lo, item);
        if (_items.Count > capacity)
        {
            _items.RemoveAt(_items.Count - 1);
        }
    }
}

/// <summary>A collected result: its key and where it lives (leaf ordinal, doc id inside the leaf).</summary>
internal readonly record struct Collected(ResultKey Key, int Leaf, int Doc);
