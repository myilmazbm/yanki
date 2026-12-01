using System.Diagnostics.Metrics;
using Yanki.Core.Diagnostics;

namespace Yanki.Search.Hosting;

/// <summary>
/// m3-search-node's instruments (<see cref="YankiInstruments.Search"/>, meter <see cref="YankiInstruments.Meters.Search"/>):
/// documents the feed applied by kind, the commit-to-searchable lag by the read that applied the row, rows that committed
/// out of id order (late rows) by the read that found them, repairs, seq placeholders, rebuild documents, the serving
/// index's size and the swept change rows. Tags only from closed sets.
/// </summary>
public sealed class SearchNodeMetrics : IDisposable
{
    /// <summary>Values of <see cref="YankiInstruments.Tags.Kind"/> on <see cref="YankiInstruments.Search.FeedDocuments"/>.</summary>
    public static class Kinds
    {
        /// <summary>A new message (eager or settle read).</summary>
        public const string New = "new";

        /// <summary>An edited message from the change table.</summary>
        public const string Edit = "edit";

        /// <summary>A deleted message.</summary>
        public const string Delete = "delete";

        /// <summary>A message the repair path read again.</summary>
        public const string Repair = "repair";

        /// <summary>
        /// On <see cref="YankiInstruments.Search.FeedLateRows"/> and <see cref="YankiInstruments.Search.FeedLag"/>: a row the
        /// recheck read applied (P20 (et)).
        /// </summary>
        public const string Recheck = "recheck";

        /// <summary>
        /// On <see cref="YankiInstruments.Search.FeedLateRows"/> and <see cref="YankiInstruments.Search.FeedLag"/>: a row the
        /// settle read applied outside the start replay.
        /// </summary>
        public const string Settle = "settle";
    }

    private readonly Meter _meter;
    private readonly Counter<long> _documents;
    private readonly Histogram<double> _lag;
    private readonly Counter<long> _repairs;
    private readonly Counter<long> _lateRows;
    private readonly Counter<long> _seqPlaceholders;
    private readonly Counter<long> _rebuildDocuments;
    private readonly Counter<long> _swept;
    private Func<long>? _indexDocuments;

    /// <summary>Creates the instruments.</summary>
    public SearchNodeMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        _meter = meterFactory.Create(YankiInstruments.Meters.Search);
        _documents = _meter.CreateCounter<long>(YankiInstruments.Search.FeedDocuments, "{document}", "Documents applied by the search feed, by kind.");
        _lag = _meter.CreateHistogram<double>(YankiInstruments.Search.FeedLag, "ms", "From a message's id time to applied in the index, by the read that applied it: the eager read sampled per caught-up page, late rows each.");
        _repairs = _meter.CreateCounter<long>(YankiInstruments.Search.FeedRepairs, "{message}", "Messages the repair path found missed by the window.");
        _lateRows = _meter.CreateCounter<long>(YankiInstruments.Search.FeedLateRows, "{row}", "Rows that committed after the eager read passed their id, by the read that found them.");
        _seqPlaceholders = _meter.CreateCounter<long>(YankiInstruments.Search.FeedSeqPlaceholders, "{seq}", "Seqs the repair found no row for and wrote a seq placeholder for.");
        _rebuildDocuments = _meter.CreateCounter<long>(YankiInstruments.Search.RebuildDocuments, "{document}", "Documents written by a rebuild.");
        _swept = _meter.CreateCounter<long>(YankiInstruments.Search.ChangesSwept, "{row}", "message_changes rows swept by retention.");
        _meter.CreateObservableGauge(YankiInstruments.Search.IndexDocuments, () => _indexDocuments?.Invoke() ?? 0, "{document}", "Documents in the serving index.");
    }

    /// <summary>Documents applied: <paramref name="kind"/> is one of <see cref="Kinds"/>.</summary>
    public void Applied(string kind, int count)
    {
        if (count > 0)
        {
            _documents.Add(count, new KeyValuePair<string, object?>(YankiInstruments.Tags.Kind, kind));
        }
    }

    /// <summary>One lag sample: <paramref name="kind"/> is <see cref="Kinds.New"/> (the eager read), <see cref="Kinds.Recheck"/> or <see cref="Kinds.Settle"/>.</summary>
    public void Lag(double milliseconds, string kind) =>
        _lag.Record(Math.Max(milliseconds, 0), new KeyValuePair<string, object?>(YankiInstruments.Tags.Kind, kind));

    /// <summary>Late rows found: <paramref name="kind"/> is <see cref="Kinds.Recheck"/> or <see cref="Kinds.Settle"/>.</summary>
    public void LateRows(string kind, int count)
    {
        if (count > 0)
        {
            _lateRows.Add(count, new KeyValuePair<string, object?>(YankiInstruments.Tags.Kind, kind));
        }
    }

    /// <summary>Seq placeholders the repair wrote.</summary>
    public void SeqPlaceholders(int count)
    {
        if (count > 0)
        {
            _seqPlaceholders.Add(count);
        }
    }

    /// <summary>Missed messages found by the repair path.</summary>
    public void Repaired(int count)
    {
        if (count > 0)
        {
            _repairs.Add(count);
        }
    }

    /// <summary>Documents a rebuild wrote.</summary>
    public void RebuildWrote(int count)
    {
        if (count > 0)
        {
            _rebuildDocuments.Add(count);
        }
    }

    /// <summary>Change rows swept.</summary>
    public void Swept(int count)
    {
        if (count > 0)
        {
            _swept.Add(count);
        }
    }

    /// <summary>Where the serving index's document count is read from.</summary>
    public void ObserveIndex(Func<long> documents) => _indexDocuments = documents;

    /// <inheritdoc />
    public void Dispose() => _meter.Dispose();
}
