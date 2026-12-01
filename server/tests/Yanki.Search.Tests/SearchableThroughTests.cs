using Yanki.Search.Feed;
using Yanki.Search.Index;

namespace Yanki.Search.Tests;

/// <summary>
/// The feed's searchable-through values (P20 (ea)): the highest applied seq below the lowest seq no read has applied yet,
/// lifted again by the repair whether or not it finds the row, so a gap that never fills cannot hide newer messages.
/// </summary>
public sealed class SearchableThroughTests
{
    private static readonly DateTime At = new(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_value_stops_below_the_lowest_unapplied_seq_and_the_repair_lifts_it()
    {
        var tracker = new SeqGapTracker(16);
        Guid c = Guid.NewGuid();

        // Applied 1..3, then 5 (4 is missing).
        foreach (long seq in new long[] { 1, 2, 3, 5 })
        {
            tracker.Observe(c, seq, At);
        }

        Assert.Equal([new SearchableThrough(c, 3)], tracker.TakeSearchable());
        Assert.Empty(tracker.TakeSearchable());

        // The tail audit says 7 exists: 6 and 7 are not applied yet; the value stays at 3 (below the first gap).
        tracker.ObserveLastSeq(c, 7, At);
        Assert.Equal([new SearchableThrough(c, 3)], tracker.TakeSearchable());

        // 4 arrives: the value moves to the next gap.
        tracker.Observe(c, 4, At.AddSeconds(1));
        Assert.Equal([new SearchableThrough(c, 5)], tracker.TakeSearchable());

        // The repair reads 6..7 and finds nothing (rows gone): the gap is removed and the value no longer held down.
        Assert.Single(tracker.TakeDue(At.AddMinutes(1)));
        Assert.Equal([new SearchableThrough(c, 7)], tracker.TakeSearchable());
    }

    [Fact]
    public void A_seq_already_applied_does_not_hold_a_value_down()
    {
        var tracker = new SeqGapTracker(16);
        Guid c = Guid.NewGuid();
        tracker.Observe(c, 10, At);
        tracker.Observe(c, 11, At); // the eager read applied 11 ahead of the settle read
        _ = tracker.TakeSearchable();

        // The audit reads a last seq the feed already applied: no gap, no change of value.
        tracker.ObserveLastSeq(c, 11, At.AddSeconds(5));
        Assert.Empty(tracker.TakeSearchable());
        Assert.Equal(0, tracker.OpenGaps);
    }

    [Fact]
    public void A_conversation_the_tracker_forgets_leaves_the_published_values()
    {
        // A long-running node: many quiet conversations, each fed once. The published map stays as bounded as the tracker.
        var tracker = new SeqGapTracker(16);
        var map = new SearchableThroughMap();
        Guid[] conversations = [.. Enumerable.Range(0, 200).Select(_ => Guid.NewGuid())];
        for (int i = 0; i < conversations.Length; i++)
        {
            tracker.Observe(conversations[i], 1, At.AddSeconds(i));
            map.Publish(tracker.TakeSearchable());
        }

        Assert.InRange(map.Count, 1, 2 * 16);
        Assert.Equal(1, map.Get(conversations[^1]));
        Assert.Equal(SearchableThroughMap.Unknown, map.Get(conversations[0]));
    }
}
