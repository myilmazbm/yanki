namespace Yanki.Search.Query;

/// <summary>
/// The three forms of the authorization filter (docs/m3-plan.md P18 (f)). They differ only in which documents the
/// walk looks at; every looked-at document passes the same check (<see cref="ScopeFilter.Allows"/>), so all three
/// return the same results.
/// </summary>
internal enum FilterForm
{
    /// <summary>The rarest text clause's postings drive; each is checked against the scopes by doc values (the visible share is large).</summary>
    TermDriven = 0,

    /// <summary>A per-segment set of the scopes' documents drives the term postings by leapfrog (few conversations).</summary>
    FilterDriven = 1,

    /// <summary>The scopes' own postings above their frontiers drive; each is checked against the text (few visible documents in all).</summary>
    ConversationDriven = 2,
}

/// <summary>What is known about a query before its walk: the numbers the form selection reads.</summary>
/// <param name="LiveDocuments">Live documents in the index.</param>
/// <param name="DrivingDocFreq">Documents holding the rarest clause's stem (and its typo alternatives); <paramref name="LiveDocuments"/> without text.</param>
/// <param name="VisibleDocuments">Σ (<c>LastSeq − VisibleFromSeq + 1</c>) of the scopes; −1 when unknown.</param>
/// <param name="Scopes">Conversations in the filter.</param>
/// <param name="Segments">Segments of the reader.</param>
/// <param name="Wanted">Results the walk collects (page size + 1).</param>
internal readonly record struct QueryShape(long LiveDocuments, long DrivingDocFreq, long VisibleDocuments, int Scopes, int Segments, int Wanted);

/// <summary>
/// Picks a filter form per query. Its own seam (P18 (g)): the selection is provisional until the search spike's
/// second step has measured several terms, phrases, the conversation-driven form and 500M documents; a measured rule
/// replaces <see cref="CostFilterFormSelector"/> without touching the walk or the contract.
/// </summary>
internal interface IFilterFormSelector
{
    /// <summary>The form for a query of this shape.</summary>
    FilterForm Select(in QueryShape shape);
}

/// <summary>
/// The first selection rule, from the spike's first step (docs/m3-measurements.md §1.7, §1.10; 30M documents, one
/// term, warm cache). The term-driven walk reads about <c>min(df, k · N / visible)</c> postings at ~0.2 µs each; when
/// that is small it wins everywhere. Otherwise the conversation-driven form costs about the visible documents (one doc
/// values read each) plus a seek per scope and segment, and the filter-driven form a seek per scope and segment plus
/// the scopes' documents. The constants are fitted to one step's data and are expected to move.
/// </summary>
internal sealed class CostFilterFormSelector : IFilterFormSelector
{
    /// <summary>Estimated postings below which the term-driven form is taken outright (~4 ms at 0.2 µs).</summary>
    public const long TermDrivenPostings = 20_000;

    /// <summary>
    /// Cost of one conversation term seek relative to one posting (dictionary lookup and enum set-up). A diagnostic run
    /// of this package (1M documents, 19 segments, warm) put a seek at about 1.5 postings; 518 quiet scopes cost 5–6 ms
    /// in the filter- and conversation-driven forms against 25–30 ms term-driven.
    /// </summary>
    public const long SeekCost = 2;

    /// <summary>Scopes above which the filter-driven form is not considered (§1.10: 20,000 scopes already cost 30–230 ms).</summary>
    public const int FilterDrivenMaxScopes = 1_000;

    /// <inheritdoc />
    public FilterForm Select(in QueryShape shape)
    {
        long n = Math.Max(1, shape.LiveDocuments);
        long df = Math.Min(shape.DrivingDocFreq, n);
        long visible = shape.VisibleDocuments < 0 ? n : Math.Clamp(shape.VisibleDocuments, 1, n);
        long termCost = (long)Math.Min(df, (double)shape.Wanted * n / visible);
        if (termCost <= TermDrivenPostings)
        {
            return FilterForm.TermDriven;
        }

        long seeks = SeekCost * shape.Scopes * Math.Max(1, shape.Segments);
        long conversationCost = shape.VisibleDocuments < 0 ? long.MaxValue : seeks + (2 * visible);
        long filterCost = shape.Scopes > FilterDrivenMaxScopes ? long.MaxValue : seeks + visible + Math.Min(df, visible);
        long best = Math.Min(termCost, Math.Min(conversationCost, filterCost));
        return best == termCost ? FilterForm.TermDriven
            : best == conversationCost ? FilterForm.ConversationDriven
            : FilterForm.FilterDriven;
    }
}

/// <summary>A selector that always answers one form (tests and the equality check of the three forms).</summary>
internal sealed class FixedFilterFormSelector(FilterForm form) : IFilterFormSelector
{
    /// <inheritdoc />
    public FilterForm Select(in QueryShape shape) => form;
}

/// <summary>
/// The provisional knobs of the query (P18 (g)): the walk's window and the typo-tolerant second query (K9: tolerance
/// only when results are few, with a bounded expansion; the K9 box of docs/protocol.md will fix the values).
/// </summary>
/// <param name="Selector">The filter form selection.</param>
/// <param name="MinWindow">First backward window of a segment, in doc ids (doubles each step).</param>
/// <param name="SinglePass">Below this many candidates in a segment the walk reads it forward once instead of in windows.</param>
/// <param name="TypoEnabled">Whether a first page with fewer results than asked is retried typo-tolerantly.</param>
/// <param name="TypoMinLength">Shortest stem that is expanded.</param>
/// <param name="TypoTwoEditsLength">Shortest stem that may differ by two edits (shorter ones: one).</param>
/// <param name="TypoMaxExpansions">Most index terms one query term expands to (the most frequent ones).</param>
/// <param name="TypoMaxCandidates">Most candidate terms examined per query term.</param>
/// <param name="SnippetLength">Longest snippet, UTF-16 units (T10: 200, provisional).</param>
internal sealed record QueryPolicy(
    IFilterFormSelector Selector,
    int MinWindow = 4_096,
    int SinglePass = 4_096,
    bool TypoEnabled = true,
    int TypoMinLength = 4,
    int TypoTwoEditsLength = 8,
    int TypoMaxExpansions = 8,
    int TypoMaxCandidates = 256,
    int SnippetLength = 200)
{
    /// <summary>The product's policy.</summary>
    public static QueryPolicy Default { get; } = new(new CostFilterFormSelector());
}
