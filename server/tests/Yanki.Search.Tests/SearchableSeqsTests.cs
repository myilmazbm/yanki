using Yanki.Search.Feed;
using Yanki.Search.Index;

namespace Yanki.Search.Tests;

/// <summary>
/// What the feed publishes of a conversation (P20 (es)): the highest applied seq and the seqs below it no read has
/// applied yet. A gap hides only its own seqs; it closes when a read applies them or the repair takes it.
/// </summary>
public sealed class SearchableSeqsTests
{
    private static readonly DateTime At = new(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_gap_holds_only_its_own_seqs_until_a_read_or_the_repair_closes_it()
    {
        var tracker = new SeqGapTracker(16);
        Guid c = Guid.NewGuid();

        // Applied 1..3, then 5 (4 is missing): 5 is published, 4 is not.
        foreach (long seq in new long[] { 1, 2, 3, 5 })
        {
            tracker.Observe(c, seq, At);
        }

        Assert.Equal("5 without 4", Single(tracker.TakeSearchable(), c));
        Assert.Empty(tracker.TakeSearchable());

        // The tail audit says 7 exists: 6 and 7 are committed but not applied yet.
        tracker.ObserveLastSeq(c, 7, At);
        Assert.Equal("7 without 4,6-7", Single(tracker.TakeSearchable(), c));

        // 4 arrives (the settle read), 6 through the change feed (an edit of a late row).
        tracker.Observe(c, 4, At.AddSeconds(1));
        tracker.Filled(c, 6);
        Assert.Equal("7 without 7", Single(tracker.TakeSearchable(), c));

        // The repair takes the rest, whether or not it finds the row (a seq placeholder stands in for a missing one).
        Assert.Single(tracker.TakeDue(At.AddMinutes(1)));
        Assert.Equal("7", Single(tracker.TakeSearchable(), c));
    }

    [Fact]
    public void A_seq_already_applied_changes_nothing()
    {
        var tracker = new SeqGapTracker(16);
        Guid c = Guid.NewGuid();
        tracker.Observe(c, 10, At);
        tracker.Observe(c, 11, At); // the eager read applied 11 ahead of the settle read
        _ = tracker.TakeSearchable();

        // The audit reads a last seq the feed already applied, the change feed a seq in no gap: no gap, no change.
        tracker.ObserveLastSeq(c, 11, At.AddSeconds(5));
        tracker.Filled(c, 10);
        Assert.Empty(tracker.TakeSearchable());
        Assert.Equal(0, tracker.OpenGaps);
    }

    [Fact]
    public void After_a_restart_a_restored_gap_hides_nothing_above_it()
    {
        // Before the restart c had 1..9 applied with 3 missing: the persisted gap is 3, and 4..9 are in the index.
        var tracker = new SeqGapTracker(16);
        Guid c = Guid.NewGuid();
        tracker.Restore([new PersistedGap(c, 3, 3, At)]);

        // The eager read applies 10 before the start replay has relearned c (the restored state knows nothing above 3): c
        // publishes nothing yet, so a request bounds it by its own last seq and assumes no gap.
        tracker.Observe(c, 10, At.AddMinutes(1));
        Assert.Empty(tracker.TakeSearchable());

        // The replay applies 1..9 again (3 still has no row), the settle read catches up: only 3 is held back.
        foreach (long seq in new long[] { 1, 2, 4, 5, 6, 7, 8, 9 })
        {
            tracker.Observe(c, seq, At.AddMinutes(1));
        }

        tracker.ReleaseRestored();
        Assert.Equal("10 without 3", Single(tracker.TakeSearchable(), c));
    }

    [Fact]
    public void A_conversation_the_tracker_forgets_leaves_the_published_values()
    {
        // A long-running node: many quiet conversations, each fed once. The published map stays as bounded as the tracker.
        var tracker = new SeqGapTracker(16);
        var map = new SearchableMap();
        Guid[] conversations = [.. Enumerable.Range(0, 200).Select(_ => Guid.NewGuid())];
        for (int i = 0; i < conversations.Length; i++)
        {
            tracker.Observe(conversations[i], 1, At.AddSeconds(i));
            map.Publish(tracker.TakeSearchable());
        }

        Assert.InRange(map.Count, 1, 2 * 16);
        Assert.Equal(1, map.Get(conversations[^1])!.High);
        Assert.Null(map.Get(conversations[0]));
    }

    private static string Single(IReadOnlyList<SearchableUpdate> updates, Guid conversation)
    {
        SearchableUpdate update = Assert.Single(updates);
        Assert.Equal(conversation, update.ConversationId);
        return Assert.IsType<SearchableSeqs>(update.Seqs).ToString();
    }
}
