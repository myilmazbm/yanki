using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Yanki.Core.Diagnostics;
using Yanki.Search.Query;

namespace Yanki.Search.Index;

/// <summary>The index's instrument (<see cref="YankiInstruments.Search.QueryDuration"/>; tag values a closed set).</summary>
internal sealed class SearchIndexMetrics
{
    /// <summary>A page was answered.</summary>
    public const string Ok = "ok";

    /// <summary>The cursor was refused.</summary>
    public const string InvalidCursor = "invalid_cursor";

    /// <summary>The request was outside the contract's bounds.</summary>
    public const string InvalidQuery = "invalid_query";

    /// <summary>The query threw (a caller that went away is not recorded).</summary>
    public const string Failed = "failed";

    private readonly Histogram<double> _queryDuration;

    public SearchIndexMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        Meter meter = meterFactory.Create(YankiInstruments.Meters.Search);
        _queryDuration = meter.CreateHistogram<double>(YankiInstruments.Search.QueryDuration, "ms", "One query inside the search index.");
    }

    /// <summary>Records one answered query.</summary>
    public void Query(double ms, string result) =>
        _queryDuration.Record(ms, new KeyValuePair<string, object?>(YankiInstruments.Tags.Result, result));
}

/// <summary>The index's log events (3500–3599, <see cref="YankiLogEventIds.SearchIndexFirst"/>). No text, no id, no body.</summary>
internal static partial class SearchIndexLog
{
    [LoggerMessage(EventId = YankiLogEventIds.SearchIndexFirst, Level = LogLevel.Information,
        Message = "Search index opened: {Documents} documents, feed position stored: {HasPosition}, new: {Created}.")]
    public static partial void Opened(ILogger logger, int documents, bool hasPosition, bool created);

    [LoggerMessage(EventId = YankiLogEventIds.SearchIndexFirst + 1, Level = LogLevel.Information,
        Message = "Search index closed; changes applied after the last commit were discarded.")]
    public static partial void Closed(ILogger logger);

    [LoggerMessage(EventId = YankiLogEventIds.SearchIndexFirst + 2, Level = LogLevel.Debug,
        Message = "Search query refused: {Result}.")]
    public static partial void Refused(ILogger logger, string result);

    /// <summary>
    /// One walk (P20 (eb)): what <c>m3-measure</c> refits the form selection from. Closed numbers only: no query text,
    /// no user, no conversation.
    /// </summary>
    [LoggerMessage(EventId = YankiLogEventIds.SearchIndexFirst + 3, Level = LogLevel.Debug,
        Message = "Search walk: form {Form} (forced: {Forced}), estimated term {TermCostMicros:F0} us, conversation {ConversationCostMicros:F0} us; {Segments} segments, {Seeks} seeks, {Postings} postings, {Advances} advances, {Candidates} candidates ({Counted} postings by the deferred count, {Deferred} segments deferred, {RunnerWindows} windows finished by the other form's scan), {Results} results in {ElapsedMs:F2} ms.")]
    public static partial void Walked(ILogger logger, FilterForm form, bool forced, double termCostMicros, double conversationCostMicros, long segments, long seeks, long postings, long advances, long candidates, long counted, long deferred, long runnerWindows, int results, double elapsedMs);

    [LoggerMessage(EventId = YankiLogEventIds.SearchIndexFirst + 4, Level = LogLevel.Warning,
        Message = "Yanki:Search:ForceFilterForm is set: every query runs in the {Form} form whatever the selection rule says (a diagnostic; leave it empty in normal operation).")]
    public static partial void FilterFormForced(ILogger logger, FilterForm form);
}
