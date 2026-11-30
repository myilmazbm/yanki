using Lucene.Net.Analysis;
using Lucene.Net.Analysis.Miscellaneous;
using Lucene.Net.Analysis.Standard;
using Lucene.Net.Analysis.Tr;
using Lucene.Net.Index;
using Lucene.Net.Index.Sorter;
using Lucene.Net.Search;
using Lucene.Net.Util;

namespace Yanki.SearchBench;

/// <summary>Field names and the one analyzer of the spike.</summary>
internal static class Fields
{
    public const string Body = "body";
    public const string Conversation = "conv";
    public const string ConversationHigh = "conv_hi";
    public const string ConversationLow = "conv_lo";
    public const string Seq = "seq";
    public const string Time = "time";
    public const string Id = "id";
    public const string Sender = "sender";
    public const string Key = "key";

    public const LuceneVersion Version = LuceneVersion.LUCENE_48;

    /// <summary>Newest first: the sort a sorted segment keeps and the order results are returned in.</summary>
    public static Sort NewestFirst() => new(new SortField(Time, SortFieldType.INT64, true));

    public static string Hex(Guid id) => id.ToString("N");

    /// <summary>The update key of a stream position (indexed only when a build has edits).</summary>
    public static string KeyOf(int position) => position.ToString("x", System.Globalization.CultureInfo.InvariantCulture);

    public static (long High, long Low) Split(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes);
        return (BitConverter.ToInt64(bytes), BitConverter.ToInt64(bytes[8..]));
    }
}

/// <summary>
/// Standard tokenizer, Turkish lower-casing (I to ı, İ to i), then ASCII folding: "görüşme", "Görüşme" and
/// "gorusme" become one term. No stemming in this step (the K9 analyzer chain is m3-search-index's); folding
/// only merges forms, so term frequencies are, if anything, slightly lower than the product's will be.
/// </summary>
internal sealed class SpikeAnalyzer : Analyzer
{
    protected override TokenStreamComponents CreateComponents(string fieldName, TextReader reader)
    {
        var tokenizer = new StandardTokenizer(Fields.Version, reader);
        TokenStream stream = new TurkishLowerCaseFilter(tokenizer);
        stream = new ASCIIFoldingFilter(stream);
        return new TokenStreamComponents(tokenizer, stream);
    }
}

/// <summary>
/// A layout = insertion order of the bulk part + merge policy (+ an optional sort pass). The sort pass is how a
/// rebuild in scan order gets newest-first segments: SortingMergePolicy sorts only the segments it merges, so a
/// flushed segment that is never merged again stays in insertion order (seen at 1M documents: force-merging to 8
/// segments left a single 990k-document flushed segment unsorted). The pass writes the bulk index once more as N
/// segments of about equal size, each rewritten newest first (SortingAtomicReader + AddIndexes).
/// <see cref="Tail"/> is the share of the stream (the newest messages) added the live feed's way, with a
/// near-real-time reopen every few thousand documents; the -nrt layouts feed the whole stream that way.
/// </summary>
internal sealed record IndexLayout(string Name, bool ScanOrder, string Policy, int SortPassSegments, string Description, double Tail = 0.01)
{
    public static readonly IReadOnlyList<IndexLayout> All =
    [
        new("feed-log-nrt", false, "log", 0, "the whole stream as the live feed (time order, NRT reopen every 2,000 documents), LogByteSizeMergePolicy", 1),
        new("feed-tiered-nrt", false, "tiered", 0, "the whole stream as the live feed, TieredMergePolicy", 1),
        new("feed-sorted-nrt", false, "sorting", 0, "the whole stream as the live feed, SortingMergePolicy(Tiered, time desc)", 1),
        new("feed-log", false, "log", 0, "bulk in time order with large flushes, LogByteSizeMergePolicy (merges adjacent segments: doc id order = time order)"),
        new("feed-tiered", false, "tiered", 0, "bulk in time order, TieredMergePolicy (the default; merges non-adjacent segments)"),
        new("feed-sorted", false, "sorting", 0, "bulk in time order, SortingMergePolicy(Tiered, time desc): merged segments newest first"),
        new("scan-tiered", true, "tiered", 0, "rebuild in scan order (conversation, seq), TieredMergePolicy"),
        new("scan-sorted", true, "sorting", 8, "rebuild in scan order (Tiered), then a sort pass into 8 newest-first segments; the tail through SortingMergePolicy(Tiered, time desc)"),
    ];

    public static IndexLayout Find(string name) =>
        All.FirstOrDefault(l => l.Name == name) ?? throw new ArgumentException($"Unknown layout '{name}'.");

    public MergePolicy CreateMergePolicy() => Policy switch
    {
        "log" => new LogByteSizeMergePolicy(),
        "tiered" => new TieredMergePolicy(),
        "sorting" => new SortingMergePolicy(new TieredMergePolicy(), Fields.NewestFirst()),
        _ => throw new InvalidOperationException(Policy),
    };
}
