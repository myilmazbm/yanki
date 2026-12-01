namespace Yanki.SearchBench;

/// <summary>
/// The filter selection rule (P18 (f)): picks a query form from what the search node knows before it reads a
/// posting: the rarest clause's document frequency (from the index; for the typo-tolerant second query, the
/// expansions' total), the request's scopes with their bounds and last seqs (so the visible total and its spread
/// over the index), the index's document count and its segment count. Each form's time is estimated as unit costs
/// times the work it will do; the unit costs come from the work counters of the 100M index of the second step and
/// the rule was checked on the 500M index (docs/m3-measurements.md section 2). They describe this tool on this
/// machine; the product refits them.
/// </summary>
internal static class Selection
{
    /// <summary>Term form: µs per scope (the access map) and per posting read.</summary>
    public static double ScopeMicros { get; set; } = 0.025;

    public static double PostingMicros { get; set; } = 0.254;

    /// <summary>Conversation form: µs per conversation term lookup and per visible document read.</summary>
    public static double SeekMicros { get; set; } = 0.425;

    public static double VisibleMicros { get; set; } = 0.206;

    /// <summary>
    /// The conversation lookups the conversation form will make: a scope is looked up in each segment it is
    /// visited in until it has yielded its visible documents, so about min(segments, visible documents of the
    /// scope) of them, at least one.
    /// </summary>
    public static long Spread(AccessProfile access, int segments)
    {
        long sum = 0;
        for (int i = 0; i < access.Conversations.Length; i++)
        {
            sum += Math.Max(1, Math.Min(segments, access.LastSeq[i] - access.FromSeq[i] + 1));
        }

        return sum;
    }

    /// <summary>
    /// The term form reads about min(df, k * N / visible) postings: the k results come from the user's share of
    /// the index, so the walk sees about k / share postings before the k-th result stops it; with fewer than k
    /// matches it reads them all.
    /// </summary>
    public static double TermDriven(long df, long scopes, long visible, long documents, int k) =>
        (ScopeMicros * scopes) + (PostingMicros * Math.Min(df, (double)k * documents / Math.Max(1, visible)));

    /// <summary>The conversation form: lookups and visible documents read.</summary>
    public static double ConversationDriven(long df, long scopes, long spread, long visible, long documents, int k)
    {
        // The newest visible documents until k of them match (a share df / N does), all of them when fewer match;
        // the lookups shrink with the share of the visible documents read (an early stop leaves older segments).
        double reads = Math.Min(visible, (double)k * documents / Math.Max(1, df));
        double seeks = Math.Max(scopes, spread * reads / Math.Max(1, visible));
        return (SeekMicros * seeks) + (VisibleMicros * reads);
    }

    public static string Choose(long df, AccessProfile access, long documents, int segments, int k, string termForm = "dv")
    {
        double term = TermDriven(df, access.Conversations.Length, access.VisibleDocuments, documents, k);
        double conv = ConversationDriven(df, access.Conversations.Length, Spread(access, segments), access.VisibleDocuments, documents, k);
        return conv < term ? "conv" : termForm;
    }
}
