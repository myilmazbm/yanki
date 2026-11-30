using Lucene.Net.Index;

namespace Yanki.Search.Index;

/// <summary>
/// The index's merge policy: <see cref="LogByteSizeMergePolicy"/> (only adjacent segments merge, so doc id order stays
/// the order of addition, P18 (e)), except for the deleted-text purge (P20 (w)): every segment that holds deleted
/// documents is rewritten on its own. Doc id order inside it is kept, no segment grows beyond the size the natural merges
/// gave it (LogMergePolicy would merge up to ten adjacent segments with deletions into one, without its size limit), and
/// a pass rewrites exactly the segments that hold deleted text.
/// </summary>
internal sealed class TimeOrderMergePolicy : LogByteSizeMergePolicy
{
    /// <inheritdoc />
    public override MergeSpecification? FindForcedDeletesMerges(SegmentInfos segmentInfos)
    {
        ArgumentNullException.ThrowIfNull(segmentInfos);
        IndexWriter writer = m_writer.Get();
        MergeSpecification? specification = null;
        foreach (SegmentCommitInfo segment in segmentInfos.Segments)
        {
            if (writer.NumDeletedDocs(segment) > 0)
            {
                specification ??= new MergeSpecification();
                specification.Add(new OneMerge([segment]));
            }
        }

        return specification;
    }
}
