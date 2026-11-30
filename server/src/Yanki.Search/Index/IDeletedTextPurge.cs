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
    /// Rewrites every segment that holds deleted documents and commits: the text of the documents deleted before the
    /// call is gone from the files once no query still reads the old segments. Runs beside the feed and the queries;
    /// one at a time. False when one already runs, when the handle is disposed meanwhile (which aborts it), or when a
    /// segment that held deletions at the start was still not rewritten after a few rounds (natural merges kept taking
    /// it); <see cref="DeletedTextSince"/> then keeps its old value, so the node tries again at its next check.
    /// </summary>
    Task<bool> PurgeDeletedTextAsync(CancellationToken cancellationToken);
}

/// <summary>When the node starts a purge (P20 (w)).</summary>
internal static class DeletedTextRule
{
    /// <summary>
    /// A purge is due when the oldest waiting deletion is older than the bound less a lead: twice the last purge's
    /// duration (at least an hour, at most half the bound), so the pass ends inside the bound without running more
    /// often than about once per bound.
    /// </summary>
    public static bool Due(DateTime? deletedSince, TimeSpan? lastPurge, TimeSpan bound, DateTime utcNow)
    {
        if (deletedSince is not { } since)
        {
            return false;
        }

        TimeSpan lead = TimeSpan.FromHours(1);
        if (lastPurge is { } last && last + last > lead)
        {
            lead = last + last;
        }

        if (lead > bound / 2)
        {
            lead = bound / 2;
        }

        return utcNow - since >= bound - lead;
    }
}
