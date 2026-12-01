using Lucene.Net.Index;
using Lucene.Net.Search;

namespace Yanki.Search.Index;

/// <summary>
/// The handle's near-real-time readers (Lucene's <c>ReaderManager</c> with one addition): a refreshed reader is published
/// only after every segment it holds has its time summary (<see cref="LeafTimeInfo"/>), so no query computes one (P20
/// (ee)). A segment carried over from the previous reader, or one the writer's merged-segment warmer already described,
/// costs a lookup; a newly flushed segment holds at most a refresh interval of the feed.
/// </summary>
internal sealed class WarmingReaderManager : ReferenceManager<DirectoryReader>
{
    /// <summary>Opens the first reader of <paramref name="writer"/>, applying its deletions. Its segments are described by the warm-up.</summary>
    public WarmingReaderManager(IndexWriter writer)
    {
        Current = DirectoryReader.Open(writer, applyAllDeletes: true);
    }

    /// <inheritdoc />
    protected override void DecRef(DirectoryReader reference) => reference.DecRef();

    /// <inheritdoc />
    /// <remarks>Null when nothing changed (Lucene's contract; the base signature does not say so).</remarks>
    protected override DirectoryReader RefreshIfNeeded(DirectoryReader referenceToRefresh)
    {
        DirectoryReader? refreshed = DirectoryReader.OpenIfChanged(referenceToRefresh);
        if (refreshed is null)
        {
            return null!;
        }

        try
        {
            foreach (AtomicReaderContext leaf in refreshed.Leaves)
            {
                LeafTimeInfo.Compute(leaf.AtomicReader);
            }
        }
        catch
        {
            refreshed.DecRef();
            throw;
        }

        return refreshed;
    }

    /// <inheritdoc />
    protected override bool TryIncRef(DirectoryReader reference) => reference.TryIncRef();

    /// <inheritdoc />
    protected override int GetRefCount(DirectoryReader reference) => reference.RefCount;
}
