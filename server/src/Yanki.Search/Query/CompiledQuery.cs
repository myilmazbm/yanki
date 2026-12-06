using Lucene.Net.Index;
using Lucene.Net.Util;
using Yanki.Core.Configuration;
using Yanki.Core.Search;
using Yanki.Search.Index;

namespace Yanki.Search.Query;

/// <summary>
/// One query, checked and ready for the walk: its text, its authorization filter, its other filters, the page size
/// and where the page starts. Built per request; the typo-tolerant alternatives are added for the second query only.
/// </summary>
internal sealed class CompiledQuery
{
    private readonly IReadOnlyList<string>[] _typo;
    private readonly Dictionary<string, long> _counts = new(StringComparer.Ordinal);

    private CompiledQuery(QueryText text, ScopeFilter scopes, HashSet<(long, long)>? senders, BytesRef[]? senderTerms, long afterTicks, long beforeTicks, int limit, SearchCursor? cursor, IReadOnlyList<string>[] typo, bool typoMode, bool hasFile)
    {
        Typo = typoMode;
        HasFile = hasFile;
        Text = text;
        Scopes = scopes;
        Senders = senders;
        SenderTerms = senderTerms;
        AfterTicks = afterTicks;
        BeforeTicks = beforeTicks;
        Limit = limit;
        Cursor = cursor;
        _typo = typo;
    }

    /// <summary>The text.</summary>
    public QueryText Text { get; }

    /// <summary>The authorization filter.</summary>
    public ScopeFilter Scopes { get; }

    /// <summary><c>from</c> as id halves; null = any sender.</summary>
    public HashSet<(long, long)>? Senders { get; }

    /// <summary><c>from</c> as <see cref="IndexFields.Sender"/> terms, each sender once; null = any sender.</summary>
    public BytesRef[]? SenderTerms { get; }

    /// <summary>M4 (m4-search-files), <c>has=file</c>: only documents holding <see cref="IndexFields.FileTerm"/>.</summary>
    public bool HasFile { get; }

    /// <summary>Smallest time accepted (<c>after ≤ createdAt</c>), UTC ticks.</summary>
    public long AfterTicks { get; }

    /// <summary>First time not accepted (<c>createdAt &lt; before</c>), UTC ticks.</summary>
    public long BeforeTicks { get; }

    /// <summary>Results per page.</summary>
    public int Limit { get; }

    /// <summary>Where the page starts; null for the first page.</summary>
    public SearchCursor? Cursor { get; }

    /// <summary>The list runs typo-tolerant (the second query, or a later page of it).</summary>
    public bool Typo { get; }

    /// <summary>Newest time a result can have: <c>before</c>, and the end of the cursor's day (results after a cursor lie in its day or older).</summary>
    public long UpperTicks =>
        Math.Min(
            BeforeTicks == long.MaxValue ? long.MaxValue : BeforeTicks - 1,
            Cursor is SearchCursor c ? ((c.After.Day + 1) * TimeSpan.TicksPerDay) - 1 : long.MaxValue);

    /// <summary>The typo-tolerant stems of clause <paramref name="clause"/> (empty unless the list is typo-tolerant).</summary>
    public IReadOnlyList<string> TypoAlternatives(int clause) => _typo[clause];

    /// <summary>
    /// Index-wide document counts of stem terms the caller already knows (the typo expansion's alternatives), so the
    /// walk need not look them up in every segment; null when none.
    /// </summary>
    public IReadOnlyDictionary<string, long>? TermFrequencies { get; private init; }

    /// <summary>
    /// Documents holding <paramref name="term"/> in <paramref name="field"/> in the whole index (deleted ones included):
    /// looked up in every segment once per query and kept (a rare term's lookup costs tens of microseconds per segment on
    /// a large index), or taken from <see cref="TermFrequencies"/>. One query, one thread.
    /// </summary>
    public long DocumentCount(IndexReader reader, string field, BytesRef term)
    {
        string text = term.Utf8ToString();
        if (field == IndexFields.Stem && TermFrequencies is not null && TermFrequencies.TryGetValue(text, out long known))
        {
            return known;
        }

        string key = field + ":" + text;
        if (!_counts.TryGetValue(key, out long count))
        {
            count = reader.DocFreq(new Term(field, term));
            _counts[key] = count;
        }

        return count;
    }

    /// <summary>The same query as a typo-tolerant list, with the alternatives of each clause (and their counts when known).</summary>
    public CompiledQuery WithTypo(IReadOnlyList<string>[] typo, IReadOnlyDictionary<string, long>? frequencies = null) =>
        new(Text, Scopes, Senders, SenderTerms, AfterTicks, BeforeTicks, Limit, Cursor, typo, typoMode: true, HasFile) { TermFrequencies = frequencies };

    /// <summary>A request without published values of the node (see the other overload).</summary>
    public static SearchIndexStatus TryCompile(SearchIndexQuery query, out CompiledQuery? compiled) => TryCompile(query, [], out compiled);

    /// <summary>
    /// Checks the request against the contract's bounds (<see cref="SearchIndexQuery"/>) and P10's text rule, and the
    /// cursor as untrusted input. <paramref name="searchable"/> is the node's published value per scope, in scope order,
    /// or empty (<see cref="ScopeFilter.Create"/>).
    /// </summary>
    public static SearchIndexStatus TryCompile(SearchIndexQuery query, ReadOnlySpan<SearchableSeqs?> searchable, out CompiledQuery? compiled)
    {
        compiled = null;
        if (query is null || query.Scopes is null || query.SenderIds is null
            || query.Scopes.Count is 0 or > SearchOptions.MaxScopes
            || query.SenderIds.Count > SearchOptions.MaxSenders
            || query.Limit is < 1 or > 50)
        {
            return SearchIndexStatus.InvalidQuery;
        }

        QueryText? text = QueryText.Parse(query.Text);
        if (text is null)
        {
            return SearchIndexStatus.InvalidQuery;
        }

        SearchCursor? cursor = null;
        if (!query.Cursor.IsEmpty)
        {
            if (!SearchCursor.TryDecode(query.Cursor.Span, query, out SearchCursor decoded))
            {
                return SearchIndexStatus.InvalidCursor;
            }

            cursor = decoded;
        }

        HashSet<(long, long)>? senders = query.SenderIds.Count == 0 ? null : [.. query.SenderIds.Select(IndexFields.Split)];
        BytesRef[]? senderTerms = query.SenderIds.Count == 0 ? null : [.. query.SenderIds.Distinct().Select(id => new BytesRef(IndexFields.Hex(id)))];
        compiled = new CompiledQuery(
            text,
            ScopeFilter.Create(query.Scopes, searchable),
            senders,
            senderTerms,
            query.After is DateTime after ? IndexFields.UtcTicks(after) : long.MinValue,
            query.Before is DateTime before ? IndexFields.UtcTicks(before) : long.MaxValue,
            query.Limit,
            cursor,
            [.. text.Clauses.Select(_ => (IReadOnlyList<string>)[])],
            typoMode: false,
            query.HasFile);
        return SearchIndexStatus.Ok;
    }
}
