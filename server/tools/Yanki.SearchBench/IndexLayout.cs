using Lucene.Net.Analysis;
using Lucene.Net.Analysis.Miscellaneous;
using Lucene.Net.Analysis.Snowball;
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
    public const string Stem = "stem";
    public const string ConversationNumber = "conv_n";
    public const string Conversation = "conv";
    public const string ConversationHigh = "conv_hi";
    public const string ConversationLow = "conv_lo";
    public const string Seq = "seq";
    public const string Time = "time";
    public const string Id = "id";
    public const string Sender = "sender";
    public const string Key = "key";

    public const LuceneVersion Version = LuceneVersion.LUCENE_48;

    public const long DayMs = 86_400_000;

    /// <summary>Newest first: the sort a sorted segment keeps and the order results are returned in.</summary>
    public static Sort NewestFirst() => new(new SortField(Time, SortFieldType.INT64, true));

    public static string Hex(Guid id) => id.ToString("N");

    /// <summary>
    /// The update key of a message: its id as 32 hex digits, the term a product deletes or replaces a message by
    /// (indexed on every document since the second step, so the index size includes it).
    /// </summary>
    public static string KeyOf(Guid messageId) => messageId.ToString("N");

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
/// The stemming chain of the second step (K9: "toplantıda" finds "toplantı"): standard tokenizer, apostrophe
/// suffix removal ("Ahmet'e" to "Ahmet"), Turkish lower-casing, the Snowball Turkish stemmer, then ASCII folding so
/// that a word typed without Turkish letters meets the same stem as far as the stemmer allows. No stop words: a
/// common word stays searchable (the costliest case for queries).
/// </summary>
internal sealed class StemAnalyzer : Analyzer
{
    protected override TokenStreamComponents CreateComponents(string fieldName, TextReader reader)
    {
        var tokenizer = new StandardTokenizer(Fields.Version, reader);
        TokenStream stream = new ApostropheFilter(tokenizer);
        stream = new TurkishLowerCaseFilter(stream);
        stream = new SnowballFilter(stream, new Lucene.Net.Tartarus.Snowball.Ext.TurkishStemmer());
        stream = new ASCIIFoldingFilter(stream);
        return new TokenStreamComponents(tokenizer, stream);
    }
}

/// <summary>
/// Which fields a build indexes and how (the K9 field options whose size the second step reports). The default
/// is the second step's measured schema: folded body with positions and stored (snippets and phrases), a stem field
/// with documents only, no norms (results are ordered by time, never scored), the message id as an update key.
/// </summary>
internal sealed record FieldOptions(bool StoreBody, bool BodyPositions, string Stem, bool Norms, bool Key)
{
    public static readonly FieldOptions Default = new(true, true, "docs", false, true);

    public static FieldOptions Parse(string? text)
    {
        FieldOptions options = Default;
        foreach (string part in (text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            options = part switch
            {
                "no-store" => options with { StoreBody = false },
                "no-positions" => options with { BodyPositions = false },
                "no-stem" => options with { Stem = "none" },
                "stem-positions" => options with { Stem = "positions" },
                "norms" => options with { Norms = true },
                "no-key" => options with { Key = false },
                _ => throw new ArgumentException($"Unknown field option '{part}'."),
            };
        }

        return options;
    }

    public override string ToString() => string.Join(',', new[]
    {
        StoreBody ? null : "no-store", BodyPositions ? null : "no-positions", Stem == "docs" ? null : Stem == "none" ? "no-stem" : "stem-positions",
        Norms ? "norms" : null, Key ? null : "no-key",
    }.Where(s => s is not null)) is { Length: > 0 } s ? s : "default";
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

    public MergePolicy CreateMergePolicy(double maxMergeMb = 0) => Policy switch
    {
        "log" => maxMergeMb > 0 ? new LogByteSizeMergePolicy { MaxMergeMB = maxMergeMb } : new LogByteSizeMergePolicy(),
        "tiered" => new TieredMergePolicy(),
        "sorting" => new SortingMergePolicy(new TieredMergePolicy(), Fields.NewestFirst()),
        _ => throw new InvalidOperationException(Policy),
    };
}
