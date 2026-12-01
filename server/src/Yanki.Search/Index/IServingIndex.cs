namespace Yanki.Search.Index;

/// <summary>
/// What the search node does to an open index beyond <see cref="Core.Search.ISearchIndexHandle"/> (P20 (ea), (ee), (ef)):
/// it decides when applied rows become searchable and publishes what is searchable of each conversation with them
/// (<see cref="SearchableMap"/>, P20 (es)), and it warms the
/// index before the node reports ready. An index handle of this build implements it; a handle that does not (a test
/// fake) is searchable as soon as a batch is applied and needs no warm-up.
/// </summary>
internal interface IServingIndex
{
    /// <summary>Something was applied since the last <see cref="Refresh"/> (or the handle was opened).</summary>
    bool HasUnrefreshed { get; }

    /// <summary>
    /// Makes everything applied before the call searchable (one reader refresh; the new segments' time summaries are
    /// computed before any query sees them), then publishes <paramref name="searchable"/>, which the caller computed
    /// before the call. The caller serializes it with its own applies; a deleted-text purge may refresh concurrently.
    /// </summary>
    void Refresh(IReadOnlyList<SearchableUpdate> searchable);

    /// <summary>
    /// Computes the time summary of every segment of the current reader, in parallel, then reads every segment's doc values
    /// and term dictionaries once, for at most <paramref name="readLimit"/> (zero skips the reading).
    /// </summary>
    Task<IndexWarmUpResult> WarmUpAsync(TimeSpan readLimit, CancellationToken cancellationToken);
}

/// <summary>What a warm-up did.</summary>
/// <param name="Segments">Segments of the reader.</param>
/// <param name="Documents">Documents (deleted ones included) of the reader.</param>
/// <param name="SummarySeconds">Time spent on the time summaries.</param>
/// <param name="SegmentsRead">Segments whose doc values and term dictionaries were read to the end.</param>
/// <param name="ReadSeconds">Time spent reading.</param>
/// <param name="LimitReached">The read limit ran out before every segment was read.</param>
internal readonly record struct IndexWarmUpResult(int Segments, long Documents, double SummarySeconds, int SegmentsRead, double ReadSeconds, bool LimitReached);
