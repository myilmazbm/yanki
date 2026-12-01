using System.Globalization;

using Lucene.Net.Index;

namespace Yanki.SearchBench;

/// <summary>
/// What the query needs to know about a segment before it reads postings: its time range, whether its doc ids
/// are strictly newest first, and the largest time before every block of <see cref="Block"/> doc ids. The last
/// one is what lets a backward read stop in a segment whose order is only roughly oldest first (the live feed
/// commits in an order that is close to, but not exactly, the order of the messages' times; an edit re-adds a
/// document with its original, older time): the read may stop before doc id <c>d</c> once the k-th result is at
/// least as new as everything before <c>d</c>, whatever the order inside. Computed once per segment when a reader
/// opens (one pass over the time doc values, one long per block); a product would keep it with the segment.
/// </summary>
internal sealed record LeafInfo(int Ord, int DocBase, int MaxDoc, int LiveDocs, long MinTime, long MaxTime, bool NewestFirst, bool OldestFirst, long Behind, long MaxLagMs, long[] PrefixMax, long[] SuffixMin)
{
    /// <summary>Doc ids per entry of <see cref="PrefixMax"/>; backward windows start on a multiple of it.</summary>
    public const int Block = 1_024;

    private const long HourMs = 3_600_000;

    /// <summary>The largest time of the documents before <paramref name="doc"/> (a multiple of <see cref="Block"/>).</summary>
    public long MaxTimeBefore(int doc) => PrefixMax[doc / Block];

    /// <summary>
    /// The smallest time of the documents from block <paramref name="block"/> to the segment's end: a cursor
    /// (second page) skips every trailing block whose documents are all newer than the cursor without reading it.
    /// </summary>
    public long MinTimeFrom(int block) => SuffixMin[block];

    public int Blocks => SuffixMin.Length;

    /// <summary>The leaf infos of a reader, reusing those of segments seen before (keyed by the segment's core).</summary>
    public static IReadOnlyList<LeafInfo> Describe(DirectoryReader reader, Dictionary<object, LeafInfo> cache)
    {
        var leaves = new List<LeafInfo>();
        foreach (AtomicReaderContext context in reader.Leaves)
        {
            object key = context.AtomicReader.CoreCacheKey;
            if (!cache.TryGetValue(key, out LeafInfo? info))
            {
                info = Describe(context);
                cache[key] = info;
            }

            leaves.Add(info with { Ord = context.Ord, DocBase = context.DocBase, LiveDocs = context.AtomicReader.NumDocs });
        }

        return leaves;
    }

    public static IReadOnlyList<LeafInfo> Describe(DirectoryReader reader) => [.. reader.Leaves.Select(Describe)];

    private static LeafInfo Describe(AtomicReaderContext context)
    {
        AtomicReader leaf = context.AtomicReader;
        NumericDocValues time = leaf.GetNumericDocValues(Fields.Time);
        long min = long.MaxValue;
        long max = long.MinValue;
        bool descending = true;
        bool ascending = true;
        long behind = 0;
        long maxLag = 0;
        long previous = 0;
        int blocks = (leaf.MaxDoc / Block) + 1;
        long[] prefixMax = new long[blocks];
        long[] blockMin = new long[blocks];
        Array.Fill(blockMin, long.MaxValue);
        prefixMax[0] = long.MinValue;
        for (int doc = 0; doc < leaf.MaxDoc; doc++)
        {
            if (doc > 0 && doc % Block == 0)
            {
                prefixMax[doc / Block] = max;
            }

            long t = time.Get(doc);
            if (doc > 0)
            {
                descending &= t <= previous;
                ascending &= t >= previous;
                maxLag = Math.Max(maxLag, max - t);
                if (max - t > HourMs)
                {
                    behind++;
                }
            }

            min = Math.Min(min, t);
            max = Math.Max(max, t);
            blockMin[doc / Block] = Math.Min(blockMin[doc / Block], t);
            previous = t;
        }

        long[] suffixMin = new long[blocks];
        long running = long.MaxValue;
        for (int b = blocks - 1; b >= 0; b--)
        {
            running = Math.Min(running, blockMin[b]);
            suffixMin[b] = running;
        }

        return new LeafInfo(context.Ord, context.DocBase, leaf.MaxDoc, leaf.NumDocs, min, max, descending, ascending, behind, maxLag, prefixMax, suffixMin);
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"#{Ord} docs {MaxDoc:N0} live {LiveDocs:N0} {Order()} time {Day(MinTime)}..{Day(MaxTime)}");

    private string Order() => NewestFirst ? "newest-first"
        : OldestFirst ? "oldest-first"
        : string.Create(CultureInfo.InvariantCulture, $"mixed ({Behind:N0} docs over 1 h older than an earlier one; largest lag {MaxLagMs / 86_400_000.0:F2} d)");

    private static string Day(long ms) => ((ms - Corpus.StartMs) / 86_400_000.0).ToString("F1", CultureInfo.InvariantCulture);
}
