namespace Yanki.Search.Query;

/// <summary>
/// The two forms of the authorization filter (docs/m3-plan.md P20 (eb), which replaced P18 (f)'s three). They differ
/// only in which documents the walk looks at; every looked-at document passes the same check
/// (<see cref="ScopeFilter.Allows"/>), so both return the same results.
/// </summary>
internal enum FilterForm
{
    /// <summary>The rarest text clause's postings drive; each is checked against the scopes by doc values (the visible share is large).</summary>
    TermDriven = 0,

    /// <summary>
    /// The scopes' own conversation postings drive, read from each segment's end backwards and counted (P20 (dz)); each
    /// visible one is checked against the text (few visible documents in all).
    /// </summary>
    ConversationDriven = 1,
}

/// <summary>What is known about a query before its walk: the numbers the form selection reads.</summary>
/// <param name="LiveDocuments">Live documents in the index (placeholders included).</param>
/// <param name="DrivingDocFreq">Documents holding the rarest clause's stem (and its typo alternatives); <paramref name="LiveDocuments"/> without text.</param>
/// <param name="VisibleDocuments">Σ (effective last − frontier + 1) over the scopes; −1 when a scope's last seq is unknown.</param>
/// <param name="Spread">Σ max(1, min(segments, the scope's visible documents)): the conversation lookups if nothing stops early.</param>
/// <param name="Scopes">Conversations in the filter.</param>
/// <param name="Segments">Segments of the reader.</param>
/// <param name="Wanted">Results the walk collects (page size + 1).</param>
internal readonly record struct QueryShape(long LiveDocuments, long DrivingDocFreq, long VisibleDocuments, long Spread, int Scopes, int Segments, int Wanted);

/// <summary>The form a query runs in and the two estimates it was chosen by (µs; the walk's log line carries them).</summary>
internal readonly record struct FormChoice(FilterForm Form, double TermCost, double ConversationCost, bool Forced);

/// <summary>
/// The selection rule of the search measurement's second step (docs/m3-measurements.md §2.6 "Seçim kuralı", §2.9 item 3;
/// <c>server/tools/Yanki.SearchBench/Selection.cs</c>): each form's time is estimated as unit costs times the work it will
/// do, and the smaller wins. The four constants are the record's starting values (that tool on that machine);
/// <c>m3-measure</c> refits them once on the product's own 500M index by forcing each form
/// (<c>Yanki:Search:ForceFilterForm</c>) and reading the walk's log line, then they are changed here.
/// </summary>
internal static class FormSelection
{
    /// <summary>Term form: µs per scope (the access map).</summary>
    public const double ScopeMicros = 0.025;

    /// <summary>Term form: µs per driving posting read.</summary>
    public const double PostingMicros = 0.254;

    /// <summary>Conversation form: µs per conversation term lookup.</summary>
    public const double SeekMicros = 0.425;

    /// <summary>Conversation form: µs per visible document read.</summary>
    public const double VisibleMicros = 0.206;

    /// <summary>
    /// Estimates both forms and picks the cheaper one, or <paramref name="forced"/> when given (the estimates are still
    /// computed for the log). Inputs that are missing decide for the term form, which needs none of them: a scope with
    /// an unknown last seq (the conversation form could not count it, its cost is unbounded) and an empty index.
    /// </summary>
    public static FormChoice Choose(in QueryShape shape, FilterForm? forced)
    {
        double n = Math.Max(1, shape.LiveDocuments);
        double df = Math.Clamp(shape.DrivingDocFreq, 0, n);
        double k = Math.Max(1, shape.Wanted);
        double term;
        double conversation;
        if (shape.VisibleDocuments < 0 || shape.LiveDocuments <= 0)
        {
            // The term form reads at most df postings; the conversation form has nothing to bound it by.
            term = (ScopeMicros * shape.Scopes) + (PostingMicros * df);
            conversation = double.PositiveInfinity;
        }
        else
        {
            // The term form reads about min(df, k · N / V) postings: the k results come from the caller's share of the
            // index. The conversation form reads the newest visible documents until k of them match (a share df / N
            // does), all of them when fewer match, and its lookups shrink with the share of them it reads.
            double v = Math.Max(1, shape.VisibleDocuments);
            term = (ScopeMicros * shape.Scopes) + (PostingMicros * Math.Min(df, k * n / v));
            double reads = Math.Min(shape.VisibleDocuments, k * n / Math.Max(1, df));
            double seeks = Math.Max(shape.Scopes, shape.Spread * reads / v);
            conversation = (SeekMicros * seeks) + (VisibleMicros * reads);
        }

        FilterForm form = forced ?? (conversation < term ? FilterForm.ConversationDriven : FilterForm.TermDriven);
        return new FormChoice(form, term, conversation, forced is not null);
    }
}

/// <summary>
/// The knobs of the query: the walk's window (provisional, P18 (g)), the forced filter form (a diagnostic) and the
/// typo-tolerant second query and the snippet, whose values the K9 box of docs/protocol.md states (P20 (x)): a change
/// there is a change of that box.
/// </summary>
/// <param name="ForcedForm">
/// The form every query runs in, whatever the rule says (<c>Yanki:Search:ForceFilterForm</c>; P20 (eb): for refitting the
/// rule's constants). Null: the rule chooses.
/// </param>
/// <param name="MinWindow">First backward window of a segment, in doc ids (doubles each step).</param>
/// <param name="SinglePass">Below this many candidates in a segment the walk reads it forward once instead of in windows.</param>
/// <param name="TypoEnabled">Whether a first page with fewer results than asked is retried typo-tolerantly.</param>
/// <param name="TypoMinLength">Shortest stem that is expanded.</param>
/// <param name="TypoTwoEditsLength">Shortest stem that may differ by two edits (shorter ones: one).</param>
/// <param name="TypoMaxExpansions">Most index terms one query term expands to (the most frequent ones).</param>
/// <param name="TypoMaxCandidates">Most candidate terms examined per query term.</param>
/// <param name="SnippetLength">Longest snippet, UTF-16 units (K9 box: 200).</param>
internal sealed record QueryPolicy(
    FilterForm? ForcedForm = null,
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
    public static QueryPolicy Default { get; } = new();

    /// <summary>
    /// Called at every periodic cancellation check of a query's loops, just before the token is read (tests: it lets one
    /// cancel a query from inside its walk). Null in the product.
    /// </summary>
    public Action? CancellationProbe { get; init; }

    /// <summary>The policy for a <c>Yanki:Search:ForceFilterForm</c> value: empty (the rule), <c>term</c> or <c>conversation</c>.</summary>
    public static QueryPolicy ForOptions(string? forceFilterForm) => ParseForm(forceFilterForm) switch
    {
        null => Default,
        FilterForm form => Default with { ForcedForm = form },
    };

    /// <summary>The form an option value names; null for empty. Throws for any other value (the options check refuses it first).</summary>
    internal static FilterForm? ParseForm(string? value) => value switch
    {
        null or "" => null,
        "term" => FilterForm.TermDriven,
        "conversation" => FilterForm.ConversationDriven,
        _ => throw new ArgumentException($"Unknown filter form '{value}'; expected empty, 'term' or 'conversation'.", nameof(value)),
    };
}
