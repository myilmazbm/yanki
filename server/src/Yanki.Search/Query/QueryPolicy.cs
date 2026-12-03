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
/// <param name="DrivingDocFreq">Documents of the rarest requirement, the term form's lead (<see cref="Requirements"/>); <paramref name="LiveDocuments"/> without any.</param>
/// <param name="Joint">
/// The share of the index expected to satisfy every requirement, the product of their shares as if independent (1 without
/// any): the share of the conversation form's visible documents that pass the requirements, and, divided by the lead's
/// share, of the term form's lead postings.
/// </param>
/// <param name="VisibleDocuments">Σ (effective last − frontier + 1) over the scopes; −1 when a scope's last seq is unknown.</param>
/// <param name="Spread">Σ max(1, min(segments, the scope's visible documents)): the conversation lookups if nothing stops early.</param>
/// <param name="Scopes">Conversations in the filter.</param>
/// <param name="Segments">Segments of the reader.</param>
/// <param name="Wanted">Results the walk collects (page size + 1).</param>
/// <param name="Parallelism">Segments a long term-form walk reads side by side (<see cref="QueryPolicy.Parallelism"/>).</param>
/// <param name="ParallelAfter">Work after which it does (<see cref="QueryPolicy.ParallelAfter"/>).</param>
internal readonly record struct QueryShape(long LiveDocuments, long DrivingDocFreq, double Joint, long VisibleDocuments, long Spread, int Scopes, int Segments, int Wanted, int Parallelism = 1, long ParallelAfter = long.MaxValue);

/// <summary>The form a query runs in and the two estimates it was chosen by (µs; the walk's log line carries them).</summary>
internal readonly record struct FormChoice(FilterForm Form, double TermCost, double ConversationCost, bool Forced);

/// <summary>
/// The selection rule (docs/m3-measurements.md §2.6 "Seçim kuralı", §2.9 item 3, §7.4; rewritten by m3-search-speed for
/// the walk that reads requirements as a conjunction): each form's time is estimated as unit costs times the work it will
/// do, and the smaller wins. Under independence a document satisfies every requirement with probability
/// <see cref="QueryShape.Joint"/> (P) and is visible with probability V / N; the term form reads the lead's postings (a
/// share ℓ of the index) until k results, min(L, k ℓ / (P v)) of them, of which a share P / ℓ get past the other
/// requirements to the scan's checks; the conversation form reads the scopes' visible documents until k pass the
/// requirements, min(V, k / P), and looks each scope up per segment it reaches. For one term (P = ℓ) this is the rule
/// before it. The constants come from 3,274 paired walks on the 500M index (the measurement's query mix, 100 ordinary
/// and 20 heavy users, each query walked in both forms back to back; m3-search-speed): a least-squares fit of each form's
/// time on its work, then the lead posting tripled and the conversation form halved, which made the rule pick the faster
/// form in 96.8 % of the pairs (fitted alone 91.8 %, the constants before 91.1 %). Checked out of sample: fitted on half
/// the users and scored on the other half, the hand factors gave 97.1 % and 96.5 % (the plain fit 92.0 % and 91.6 %);
/// on a second paired run with 100 other ordinary users and 4 segments side by side (the default on 8 processors), these
/// constants picked the faster form in 97.4 % of 3,277 pairs, the loss over all pairs p99 5.8 ms (the plain fit 93.3 %,
/// 28.6 ms).
/// <para><b>When the estimate is wrong</b> (m3-search-skew). Independence is the rule's blind spot: a caller whose
/// visible documents are mostly a channel whose messages match nothing gets a small conversation estimate (80 µs) and a
/// walk that would read every visible document. The rule is unchanged; the walk no longer pays without limit for its
/// mistakes (<see cref="QueryWalk"/>): a segment where some requirement has no document is not read (its scope documents
/// go to a deferred count that reads at most <see cref="QueryPolicy.CountAhead"/> units plus as much as the walk), and once
/// the walk has done S units (<see cref="Units"/>: twice the chosen form's estimate E, or the other form's estimate when
/// that is more, at most 4 E, at least <see cref="QueryPolicy.RunnerAfter"/>) the other form's scan reads every window
/// beside it, one turn in <see cref="QueryPolicy.RunnerRatio"/> + 1, and leads once it finishes a window first.
/// A page then costs at most about 2 (r + 1) times the cheaper form's work, plus S, <see cref="QueryPolicy.CountAhead"/>
/// and a few turns per segment; S is bounded by the chosen form's estimate, not by the cheaper form's actual work.
/// The estimate in µs is turned into work units (<see cref="QueryWork.Units"/>) by <see cref="PostingMicros"/>.</para>
/// </summary>
internal static class FormSelection
{
    /// <summary>Term form: µs per scope (the access map).</summary>
    public const double ScopeMicros = 0.0935;

    /// <summary>Term form: µs per lead posting (with the followers' advances it causes).</summary>
    public const double PostingMicros = 0.036;

    /// <summary>Term form: µs per candidate past the requirements (the scan's checks).</summary>
    public const double CandidateMicros = 0.0644;

    /// <summary>Conversation form: µs per conversation term lookup.</summary>
    public const double SeekMicros = 0.27;

    /// <summary>Conversation form: µs per visible document read (its seq, the count, the requirements' check).</summary>
    public const double VisibleMicros = 0.117;

    /// <summary>
    /// Estimates both forms and picks the cheaper one, or <paramref name="forced"/> when given (the estimates are still
    /// computed for the log). Inputs that are missing decide for the term form, which needs none of them: a scope with
    /// an unknown last seq (the conversation form could not count it, its cost is unbounded) and an empty index.
    /// </summary>
    public static FormChoice Choose(in QueryShape shape, FilterForm? forced)
    {
        double n = Math.Max(1, shape.LiveDocuments);
        double lead = Math.Clamp(shape.DrivingDocFreq, 0, n);
        double joint = Math.Clamp(shape.Joint, 0, 1);
        double k = Math.Max(1, shape.Wanted);
        double term;
        double conversation;
        if (shape.VisibleDocuments < 0 || shape.LiveDocuments <= 0)
        {
            // The term form reads at most the lead's postings; the conversation form has nothing to bound it by.
            term = (ScopeMicros * shape.Scopes) + (PostingMicros * Wall(lead, shape)) + (CandidateMicros * Wall(lead, shape) * Pass(joint, lead / n));
            conversation = double.PositiveInfinity;
        }
        else
        {
            double v = Math.Max(1, shape.VisibleDocuments) / n;
            double pass = Pass(joint, lead / n);
            double leadReads = Wall(Math.Min(lead, k / Math.Max(pass * v, 1e-18)), shape);
            term = (ScopeMicros * shape.Scopes) + (PostingMicros * leadReads) + (CandidateMicros * leadReads * pass);
            double reads = Math.Min(shape.VisibleDocuments, k / Math.Max(joint, 1e-18));
            double seeks = Math.Max(shape.Scopes, shape.Spread * reads / Math.Max(1, shape.VisibleDocuments));
            conversation = (SeekMicros * seeks) + (VisibleMicros * reads);
        }

        FilterForm form = forced ?? (conversation < term ? FilterForm.ConversationDriven : FilterForm.TermDriven);
        return new FormChoice(form, term, conversation, forced is not null);
    }

    /// <summary>An estimate in work units (<see cref="QueryWork.Units"/>: a lead posting is one).</summary>
    public static double Units(double micros) => micros / PostingMicros;

    /// <summary>
    /// Lead postings as wall-clock work: past the side-by-side threshold (counted in lead postings and advances, about two
    /// units a posting) the rest is shared by the threads.
    /// </summary>
    private static double Wall(double leadReads, in QueryShape shape)
    {
        double serial = Math.Min(leadReads, shape.ParallelAfter / 2.0);
        return serial + ((leadReads - serial) / Math.Max(1, shape.Parallelism));
    }

    /// <summary>The share of the lead's postings that satisfy every requirement: P / ℓ (1 when the lead is the only one).</summary>
    private static double Pass(double joint, double leadShare) => leadShare <= 0 ? 0 : Math.Min(1, joint / leadShare);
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
/// <param name="TypoMaxTerms">
/// Most clauses of the text query (every term; a quoted phrase is one, a word written twice is two, short and digit
/// terms count) for which typo tolerance is tried; a query with more is not retried typo-tolerantly at all (P20 (he) (1)).
/// </param>
/// <param name="SnippetLength">Longest snippet, UTF-16 units (K9 box: 200).</param>
/// <param name="Parallelism">
/// Segments a term-form walk reads side by side once it has done <paramref name="ParallelAfter"/> units of work (lead
/// postings and advances) without filling its page; 1 reads them one after the other. The default is half the processors
/// the process may use, at least 1 and at most 8.
/// </param>
/// <param name="ParallelAfter">Work units after which a term-form walk reads its next segments side by side.</param>
/// <param name="RunnerAfter">
/// Walk work (<see cref="QueryWork.Units"/>) after which the other form runs beside the chosen one in every window, at
/// least (m3-search-skew; <see cref="QueryWalk"/>): the walk starts it after twice its own form's estimate (or the other
/// form's estimate, at most four times its own) or after this many units, whichever is more. <see cref="long.MaxValue"/>:
/// never (the chosen form alone, a diagnostic).
/// </param>
/// <param name="RunnerChunk">Units the other form reads per turn once it runs.</param>
/// <param name="RunnerRatio">Turns of the chosen form per turn of the other: the chosen form reads <c>RunnerRatio × RunnerChunk</c> units a turn.</param>
/// <param name="CountAhead">
/// Units the deferred count may read before the walk has done any (m3-search-skew): after that it reads at most as much
/// as the walk. <see cref="long.MaxValue"/>: every deferred segment is counted at once (the conversation form as before).
/// </param>
internal sealed record QueryPolicy(
    FilterForm? ForcedForm = null,
    int MinWindow = 4_096,
    int SinglePass = 4_096,
    bool TypoEnabled = true,
    int TypoMinLength = 4,
    int TypoTwoEditsLength = 8,
    int TypoMaxExpansions = 8,
    int TypoMaxCandidates = 256,
    int TypoMaxTerms = 8,
    int SnippetLength = 200,
    int Parallelism = -1,
    long ParallelAfter = 500_000,
    long RunnerAfter = 4_096,
    int RunnerChunk = 64,
    int RunnerRatio = 4,
    long CountAhead = 4_096)
{
    /// <summary>The product's policy.</summary>
    public static QueryPolicy Default { get; } = new();

    /// <summary>The side-by-side degree: <see cref="Parallelism"/>, or its default when not set (−1).</summary>
    public int Parallelism { get; init; } = Parallelism > 0 ? Parallelism : Math.Clamp(Environment.ProcessorCount / 2, 1, 8);

    /// <summary>
    /// Called at every periodic cancellation check of a query's loops, just before the token is read (tests: it lets one
    /// cancel a query from inside its walk). Null in the product.
    /// </summary>
    public Action? CancellationProbe { get; init; }

    /// <summary>
    /// The policy for a <c>Yanki:Search:ForceFilterForm</c> value: empty (the rule), <c>term</c> or <c>conversation</c>. A
    /// forced form runs alone, as the knob says (P20 (eb): refitting the rule measures each form by itself): the other scan
    /// never starts beside it and every deferred segment is counted at once (m3-search-skew).
    /// </summary>
    public static QueryPolicy ForOptions(string? forceFilterForm) => ParseForm(forceFilterForm) switch
    {
        null => Default,
        FilterForm form => Default with { ForcedForm = form, RunnerAfter = long.MaxValue, CountAhead = long.MaxValue },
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
