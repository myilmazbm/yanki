using System.Runtime.CompilerServices;
using Lucene.Net.Index;

namespace Yanki.Search.Index;

/// <summary>
/// What the newest-first walk knows about a segment before it reads postings (docs/m3-measurements.md §1.10): its
/// time range and, for every block of <see cref="Block"/> doc ids, the largest time of all documents before the block.
/// The last one makes the early stop exact for any order inside the segment: a walk that reads the segment backwards
/// in windows may stop before doc id <c>d</c> once its k-th result is better than anything with the largest time
/// before <c>d</c>. Edits re-add a document with its original (older) time and the feed's order is only close to time
/// order; both only make the stop come later, never wrong. Deleted documents keep their time here, which loosens the
/// bound and keeps it exact.
/// </summary>
/// <remarks>
/// Computed once per segment core (one pass over the time doc values, one long per block) and cached by the core's
/// identity, which survives reopening and new deletions; a merged segment is a new core. Never on the query path (P20
/// (ee)): the warm-up computes it for every segment before the node is ready (<see cref="IndexWarmUp"/>), the reader
/// manager for every new segment before a refreshed reader is published (<see cref="WarmingReaderManager"/>), and the
/// writer's merged-segment warmer for a merged segment before the merge is visible.
/// </remarks>
internal sealed class LeafTimeInfo
{
    /// <summary>Doc ids per <see cref="MaxTicksBefore"/> entry; backward windows start on a multiple of it.</summary>
    public const int Block = 1_024;

    private static readonly ConditionalWeakTable<object, LeafTimeInfo> Cache = [];

    private readonly long[] _prefixMax;

    private LeafTimeInfo(long minTicks, long maxTicks, long[] prefixMax)
    {
        MinTicks = minTicks;
        MaxTicks = maxTicks;
        _prefixMax = prefixMax;
    }

    /// <summary>The oldest time in the segment (<see cref="long.MaxValue"/> when it is empty).</summary>
    public long MinTicks { get; }

    /// <summary>The newest time in the segment (<see cref="long.MinValue"/> when it is empty).</summary>
    public long MaxTicks { get; }

    /// <summary>The largest time of the documents with a doc id below <paramref name="doc"/>, a multiple of <see cref="Block"/>.</summary>
    public long MaxTicksBefore(int doc) => _prefixMax[doc / Block];

    /// <summary>
    /// The description of <paramref name="leaf"/>'s core for a query: already computed (see the remarks). Computing it
    /// here would be a defect of the reader's path to the query; it is still computed rather than failing the query.
    /// </summary>
    public static LeafTimeInfo Of(AtomicReader leaf)
    {
        ArgumentNullException.ThrowIfNull(leaf);
        return Cache.TryGetValue(leaf.CoreCacheKey, out LeafTimeInfo? info) ? info : Compute(leaf);
    }

    /// <summary>Computes and caches the description of <paramref name="leaf"/>'s core unless it is cached (warm-up, refresh, merge).</summary>
    public static LeafTimeInfo Compute(AtomicReader leaf)
    {
        ArgumentNullException.ThrowIfNull(leaf);
        return Cache.GetValue(leaf.CoreCacheKey, _ => Describe(leaf));
    }

    /// <summary>Whether <paramref name="leaf"/>'s core has its description.</summary>
    public static bool IsComputed(AtomicReader leaf) => Cache.TryGetValue(leaf.CoreCacheKey, out _);

    private static LeafTimeInfo Describe(AtomicReader leaf)
    {
        int maxDoc = leaf.MaxDoc;
        long[] prefixMax = new long[(maxDoc / Block) + 1];
        prefixMax[0] = long.MinValue;
        long min = long.MaxValue;
        long max = long.MinValue;
        NumericDocValues? ticks = leaf.GetNumericDocValues(IndexFields.Ticks);
        for (int doc = 0; doc < maxDoc; doc++)
        {
            if (doc > 0 && doc % Block == 0)
            {
                prefixMax[doc / Block] = max;
            }

            long t = ticks?.Get(doc) ?? 0;
            min = Math.Min(min, t);
            max = Math.Max(max, t);
        }

        return new LeafTimeInfo(min, max, prefixMax);
    }
}
