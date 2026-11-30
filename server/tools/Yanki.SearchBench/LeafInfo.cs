using System.Globalization;

using Lucene.Net.Index;

namespace Yanki.SearchBench;

/// <summary>
/// What the query needs to know about a segment before it reads postings: its time range and whether its doc
/// ids are in newest-first order. Computed once per segment when a reader opens (one pass over the time doc
/// values); a product would keep it with the segment (SortingMergePolicy.IsSorted and the segment's min/max).
/// </summary>
internal sealed record LeafInfo(int Ord, int DocBase, int MaxDoc, int LiveDocs, long MinTime, long MaxTime, bool NewestFirst, bool OldestFirst)
{
    public static IReadOnlyList<LeafInfo> Describe(DirectoryReader reader)
    {
        var leaves = new List<LeafInfo>();
        foreach (AtomicReaderContext context in reader.Leaves)
        {
            AtomicReader leaf = context.AtomicReader;
            NumericDocValues time = leaf.GetNumericDocValues(Fields.Time);
            long min = long.MaxValue;
            long max = long.MinValue;
            bool descending = true;
            bool ascending = true;
            long previous = 0;
            for (int doc = 0; doc < leaf.MaxDoc; doc++)
            {
                long t = time.Get(doc);
                min = Math.Min(min, t);
                max = Math.Max(max, t);
                if (doc > 0)
                {
                    descending &= t <= previous;
                    ascending &= t >= previous;
                }

                previous = t;
            }

            leaves.Add(new LeafInfo(context.Ord, context.DocBase, leaf.MaxDoc, leaf.NumDocs, min, max, descending, ascending));
        }

        return leaves;
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"#{Ord} docs {MaxDoc:N0} {(NewestFirst ? "newest-first" : OldestFirst ? "oldest-first" : "mixed")} time {Day(MinTime)}..{Day(MaxTime)}");

    private static string Day(long ms) => ((ms - Corpus.StartMs) / 86_400_000.0).ToString("F1", CultureInfo.InvariantCulture);
}
