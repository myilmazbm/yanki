namespace Yanki.Search.Index;

/// <summary>
/// The deleted-text purge of an open index (P20 (w); docs/operations.md 4.5 "Silinen metin"). An index handle of this
/// build implements it next to <see cref="Core.Search.ISearchIndexHandle"/>; the search node runs it on the schedule of
/// <see cref="DeletedTextRule"/>.
/// </summary>
internal interface IDeletedTextPurge
{
    /// <summary>
    /// When the oldest deletion that is still in the files became visible in this index (UTC; an edit deletes the old
    /// document), or null when none waits. Stored with every commit, so it survives a restart.
    /// </summary>
    DateTime? DeletedTextSince { get; }

    /// <summary>How long the last completed purge took; null before the first (stored with the commit too).</summary>
    TimeSpan? LastPurgeDuration { get; }

    /// <summary>
    /// Rewrites every segment that holds deleted documents, one at a time, committing after each: the text of the
    /// documents deleted before the call is gone from the files once no query still reads the old segments. Runs beside the feed and the queries;
    /// one at a time. False when one already runs, when the handle is disposed meanwhile (which aborts it), or when a
    /// segment that held deletions at the start was still not rewritten after a few rounds (natural merges kept taking
    /// it); <see cref="DeletedTextSince"/> then keeps its old value, and the node tries again after the wait of
    /// <see cref="DeletedTextSchedule"/>.
    /// </summary>
    Task<bool> PurgeDeletedTextAsync(CancellationToken cancellationToken);
}

/// <summary>When the node starts a purge (P20 (w)).</summary>
internal static class DeletedTextRule
{
    /// <summary>
    /// A purge is due when the oldest waiting deletion is older than the bound less the <see cref="Lead"/>, so the pass
    /// ends inside the bound without running more often than about once per bound.
    /// </summary>
    public static bool Due(DateTime? deletedSince, TimeSpan? lastPurge, TimeSpan bound, DateTime utcNow) =>
        deletedSince is { } since && utcNow - since >= bound - Lead(lastPurge, bound);

    /// <summary>
    /// Twice the last purge's duration, at least an hour, at most half the bound: how early a pass starts, and how long
    /// the node waits after a pass that failed or left a segment unrewritten before it tries again.
    /// </summary>
    public static TimeSpan Lead(TimeSpan? lastPurge, TimeSpan bound)
    {
        TimeSpan lead = TimeSpan.FromHours(1);
        if (lastPurge is { } last && last + last > lead)
        {
            lead = last + last;
        }

        return lead > bound / 2 ? bound / 2 : lead;
    }
}

/// <summary>
/// The node's purge schedule: <see cref="DeletedTextRule"/>, and after a pass that failed or ended incomplete (its clock
/// stays, so the rule stays due) a wait of one <see cref="DeletedTextRule.Lead"/> before that index is tried again, so a
/// lasting cause (a full disk, a segment natural merges keep holding) does not turn into back-to-back full passes.
/// Kept in memory: a restart tries again at once.
/// </summary>
internal sealed class DeletedTextSchedule
{
    private readonly System.Threading.Lock _gate = new();
    private string? _missedGeneration;
    private DateTime _retryAt;

    /// <summary>Whether a pass over the index of <paramref name="generation"/> is due now.</summary>
    public bool Due(string generation, IDeletedTextPurge purge, TimeSpan bound, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(purge);
        lock (_gate)
        {
            if (string.Equals(generation, _missedGeneration, StringComparison.Ordinal) && utcNow < _retryAt)
            {
                return false;
            }
        }

        return DeletedTextRule.Due(purge.DeletedTextSince, purge.LastPurgeDuration, bound, utcNow);
    }

    /// <summary>Notes a pass over <paramref name="generation"/> that failed or ended incomplete; returns the wait.</summary>
    public TimeSpan Missed(string generation, TimeSpan? lastPurge, TimeSpan bound, DateTime utcNow)
    {
        TimeSpan wait = DeletedTextRule.Lead(lastPurge, bound);
        lock (_gate)
        {
            _missedGeneration = generation;
            _retryAt = utcNow + wait;
        }

        return wait;
    }
}
