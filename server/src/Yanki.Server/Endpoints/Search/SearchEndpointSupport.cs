using System.Buffers.Text;
using System.Diagnostics.Metrics;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;

namespace Yanki.Server.Endpoints.Search;

/// <summary>
/// The search cursor on the HTTP side (docs/protocol.md "Arama (M3)", "İmleç"): unpadded base64url of the search node's
/// opaque bytes. The api node only checks the form (alphabet, length, at most <see cref="SearchOptions.MaxCursorLength"/>
/// characters) and passes the bytes on; what they mean is the search node's to judge.
/// </summary>
internal static class SearchCursor
{
    /// <summary>Decodes an unpadded base64url cursor; false for any other form.</summary>
    public static bool TryDecode(string text, out byte[] bytes)
    {
        bytes = [];
        if (text.Length is 0 or > SearchOptions.MaxCursorLength || text.Length % 4 == 1)
        {
            return false;
        }

        foreach (char c in text)
        {
            if (c is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_'))
            {
                return false;
            }
        }

        byte[] buffer = new byte[Base64Url.GetMaxDecodedLength(text.Length)];
        if (!Base64Url.TryDecodeFromChars(text, buffer, out int written))
        {
            return false;
        }

        bytes = written == buffer.Length ? buffer : buffer[..written];
        return true;
    }

    /// <summary>The unpadded base64url form of <paramref name="bytes"/>.</summary>
    public static string Encode(ReadOnlySpan<byte> bytes) => Base64Url.EncodeToString(bytes);
}

/// <summary>
/// Instruments of the search endpoint (meter <c>Yanki.Search</c>): the request duration by answer and the scopes a
/// request carried. Tags only from the closed set <c>YankiInstruments.TagValues.SearchResults</c>.
/// </summary>
internal sealed class SearchEndpointMetrics
{
    private readonly Histogram<double> _duration;
    private readonly Histogram<long> _scopes;

    public SearchEndpointMetrics(IMeterFactory meters)
    {
        Meter meter = meters.Create(YankiInstruments.Meters.Search);
        _duration = meter.CreateHistogram<double>(
            YankiInstruments.Search.RequestDuration, "ms", "One search request on the api node, authorization read and failover included.");
        _scopes = meter.CreateHistogram<long>(
            YankiInstruments.Search.RequestScopes, "{scope}", "Scopes one search request carried.");
    }

    public void Record(TimeSpan elapsed, string result, int scopes)
    {
        _duration.Record(elapsed.TotalMilliseconds, new KeyValuePair<string, object?>(YankiInstruments.Tags.Result, result));
        if (scopes > 0)
        {
            _scopes.Record(scopes);
        }
    }
}

/// <summary>Log messages of the search endpoint (m3-search-query's range; never the query, a user or a conversation).</summary>
internal static partial class SearchEndpointLog
{
    [LoggerMessage(EventId = YankiLogEventIds.SearchQueryFirst + 50, Level = LogLevel.Error,
        Message = "A search node returned {Dropped} hit(s) outside the scopes read for the request; they were dropped.")]
    public static partial void HitsOutsideScopes(ILogger logger, int dropped);
}
