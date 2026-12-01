using Lucene.Net.Index;
using Lucene.Net.Util;

namespace Yanki.Search.Index;

/// <summary>
/// The warm-up of an index before the node reports ready (P20 (ee); docs/m3-measurements.md §2.8: a cold first query
/// cost seconds where a warm one cost milliseconds). Two steps over the segments, largest first, several at a time:
/// (1) every segment's time summary (<see cref="LeafTimeInfo"/>), always to the end, so no query computes one;
/// (2) bounded by the read limit, every segment's numeric doc values read once from the first document to the last (the
/// walk reads them per candidate) and its term dictionaries opened, the conversation dictionary walked to its end (every
/// filter form seeks it per scope). Lucene 4.8's block-tree dictionary loads its terms index into memory when a segment
/// opens; the text dictionaries' blocks are read by the queries that need them (walking them all would cost more than it
/// saves). The stored fields are not read: a page reads at most its own hits.
/// </summary>
internal static class IndexWarmUp
{
    /// <summary>Documents read between two checks of the time limit.</summary>
    private const int CheckEvery = 1 << 16;

    private static long _sink;

    /// <summary>Runs the warm-up over <paramref name="reader"/>'s segments.</summary>
    public static async Task<IndexWarmUpResult> RunAsync(DirectoryReader reader, TimeSpan readLimit, TimeProvider time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(time);
        AtomicReader[] leaves = [.. reader.Leaves.Select(leaf => leaf.AtomicReader).OrderByDescending(leaf => leaf.MaxDoc)];
        long documents = leaves.Sum(leaf => (long)leaf.MaxDoc);
        var parallel = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8),
            CancellationToken = cancellationToken,
        };

        long started = time.GetTimestamp();
        await Parallel.ForEachAsync(leaves, parallel, static (leaf, _) =>
        {
            LeafTimeInfo.Compute(leaf);
            return ValueTask.CompletedTask;
        });
        double summarySeconds = time.GetElapsedTime(started).TotalSeconds;

        if (readLimit <= TimeSpan.Zero || leaves.Length == 0)
        {
            return new IndexWarmUpResult(leaves.Length, documents, summarySeconds, 0, 0, LimitReached: readLimit <= TimeSpan.Zero && leaves.Length > 0);
        }

        started = time.GetTimestamp();
        int read = 0;
        bool limitReached = false;
        using var limit = new CancellationTokenSource(readLimit, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            var bounded = new ParallelOptions { MaxDegreeOfParallelism = parallel.MaxDegreeOfParallelism, CancellationToken = linked.Token };
            await Parallel.ForEachAsync(leaves, bounded, (leaf, token) =>
            {
                Read(leaf, token);
                Interlocked.Increment(ref read);
                return ValueTask.CompletedTask;
            });
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            limitReached = true;
        }

        return new IndexWarmUpResult(leaves.Length, documents, summarySeconds, read, time.GetElapsedTime(started).TotalSeconds, limitReached);
    }

    private static void Read(AtomicReader leaf, CancellationToken cancellationToken)
    {
        int maxDoc = leaf.MaxDoc;
        long sum = 0;
        foreach (FieldInfo field in leaf.FieldInfos)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (field.DocValuesType == DocValuesType.NUMERIC && leaf.GetNumericDocValues(field.Name) is { } values)
            {
                for (int doc = 0; doc < maxDoc; doc++)
                {
                    sum += values.Get(doc);
                    if ((doc & (CheckEvery - 1)) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
            }

            if (!field.IsIndexed || leaf.GetTerms(field.Name) is not { } terms)
            {
                continue;
            }

            TermsEnum termsEnum = terms.GetEnumerator();
            if (string.Equals(field.Name, IndexFields.Conversation, StringComparison.Ordinal))
            {
                int count = 0;
                while (termsEnum.MoveNext())
                {
                    if ((++count & (CheckEvery - 1)) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }

                sum += count;
            }
            else
            {
                // The first block of the dictionary: the root of every seek.
                termsEnum.SeekCeil(new BytesRef());
            }
        }

        // Keeps the reads from being optimized away.
        Interlocked.Add(ref _sink, sum);
    }
}
