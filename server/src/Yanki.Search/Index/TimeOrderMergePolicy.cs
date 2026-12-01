using Lucene.Net.Index;

namespace Yanki.Search.Index;

/// <summary>
/// The index's merge policy: <see cref="LogByteSizeMergePolicy"/> (only adjacent segments merge, so doc id order stays
/// the order of addition, P18 (e)), except for the deleted-text purge (P20 (w)): a forced deletes merge rewrites only the
/// segment named by <see cref="PurgeSegment"/>, on its own. Doc id order inside it is kept, no segment grows beyond the
/// size the natural merges gave it (LogMergePolicy would merge up to ten adjacent segments with deletions into one,
/// without its size limit), and the purge hands the writer one segment at a time: the writer's
/// <see cref="ConcurrentMergeScheduler"/> stalls every thread that calls into it (the feed's refresh does) while more
/// merges are pending than it queues, so a pass that registered every segment at once held the feed for most of the pass.
/// </summary>
internal sealed class TimeOrderMergePolicy : LogByteSizeMergePolicy
{
    private volatile string? _purgeSegment;

    /// <summary>The segment the next forced deletes merge rewrites; null: none (only the purge forces deletes merges).</summary>
    public string? PurgeSegment
    {
        get => _purgeSegment;
        set => _purgeSegment = value;
    }

    /// <inheritdoc />
    public override MergeSpecification? FindForcedDeletesMerges(SegmentInfos segmentInfos)
    {
        ArgumentNullException.ThrowIfNull(segmentInfos);
        if (_purgeSegment is not { } name)
        {
            return null;
        }

        IndexWriter writer = m_writer.Get();
        foreach (SegmentCommitInfo segment in segmentInfos.Segments)
        {
            // A segment a natural merge holds is skipped (the writer would refuse it); that merge drops its deletions too.
            if (string.Equals(segment.Info.Name, name, StringComparison.Ordinal)
                && writer.NumDeletedDocs(segment) > 0
                && !writer.MergingSegments.Contains(segment))
            {
                var specification = new MergeSpecification();
                specification.Add(new OneMerge([segment]));
                return specification;
            }
        }

        return null;
    }
}
