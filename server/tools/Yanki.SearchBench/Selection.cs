namespace Yanki.SearchBench;

/// <summary>
/// The filter selection rule (P18 (f)): picks a query form from what the search node knows before it reads a
/// posting: the rarest clause's document frequency (from the index), the number of scopes and the visible total
/// (the request carries each scope's bound and last seq), the index's document count and segment count. Each form's
/// cost is estimated as a linear function of the work it will do; the constants were fitted on the 100M index of
/// the second step and checked on the 500M index (docs/m3-measurements.md section 2), so they describe this tool on
/// this machine, not the product.
/// </summary>
internal static class Selection
{
    // Fitted constants (µs per unit); see section 2 of the record for the fit and its check.
    public static double PostingMicros { get; set; } = 0.12;

    public static double ScopeMicros { get; set; } = 0.15;

    public static double SeekMicros { get; set; } = 0.25;

    public static double VisibleMicros { get; set; } = 0.30;

    public static double BitsetDocMicros { get; set; } = 0.02;

    /// <summary>
    /// The term-driven form reads about min(df, k * N / visible) postings: the k results come from the user's share
    /// of the index, so the walk sees about k / share postings before the k-th result stops it; with fewer than k
    /// matches it reads them all.
    /// </summary>
    public static double TermDriven(long df, long scopes, long visible, long documents, int k) =>
        (ScopeMicros * scopes) + (PostingMicros * Math.Min(df, (double)k * documents / Math.Max(1, visible)));

    /// <summary>The conversation-driven form looks every scope up in the segments it visits and reads the visible documents.</summary>
    public static double ConversationDriven(long scopes, long visible, int segments) =>
        (SeekMicros * scopes * segments) + (VisibleMicros * visible);

    /// <summary>The filter-driven form looks every scope up in every segment and sets a bit per document of the scopes' conversations.</summary>
    public static double FilterDriven(long scopes, long conversationDocuments, int segments) =>
        (SeekMicros * scopes * segments) + (BitsetDocMicros * conversationDocuments);

    public static string Choose(long df, AccessProfile access, long documents, int segments, int k, string termForm = "dvn")
    {
        long scopes = access.Conversations.Length;
        double term = TermDriven(df, scopes, access.VisibleDocuments, documents, k);
        double conv = ConversationDriven(scopes, access.VisibleDocuments, segments);
        return conv < term ? "conv" : termForm;
    }
}
