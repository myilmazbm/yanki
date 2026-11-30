using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;

using Lucene.Net.Documents;
using Lucene.Net.Index;
using Lucene.Net.Index.Sorter;
using Lucene.Net.Store;

using Yanki.Seed;

using LuceneDirectory = Lucene.Net.Store.Directory;

namespace Yanki.SearchBench;

/// <summary>
/// Builds one index: the bulk part (the stream's first <c>1 - tail</c> share) in the layout's insertion order,
/// then the tail (the newest messages) in time order with a near-real-time reopen every
/// <see cref="BuildOptions.TailFlushDocuments"/> documents, the way a search node keeps feeding after a rebuild.
/// Text is generated on worker threads in stream position order; one thread adds documents, so the doc id order
/// inside a flushed segment is exactly the insertion order.
/// </summary>
internal static class IndexBuilder
{
    public static async Task<int> RunAsync(BuildOptions options, TextWriter output, CancellationToken cancellationToken)
    {
        IndexLayout layout = IndexLayout.Find(options.Layout);
        if (options.Edits > 0 && layout.ScanOrder)
        {
            await output.WriteLineAsync("Edits need time-order insertion (an edited document must already be in the index).").ConfigureAwait(false);
            return 2;
        }

        System.IO.Directory.CreateDirectory(options.IndexPath);
        if (System.IO.Directory.EnumerateFileSystemEntries(options.IndexPath).Any())
        {
            await output.WriteLineAsync($"Index directory '{options.IndexPath}' is not empty.").ConfigureAwait(false);
            return 2;
        }

        var total = Stopwatch.StartNew();
        Corpus corpus = Corpus.Create(options.Seed, options.Documents);
        int tailStart = (int)(options.Documents * (1 - (options.TailFraction ?? layout.Tail)));
        int[] bulk = layout.ScanOrder ? corpus.ScanOrder(tailStart) : [.. Enumerable.Range(0, tailStart)];
        await output.WriteLineAsync($"corpus ready in {total.Elapsed.TotalSeconds:F1} s: {options.Documents:N0} documents, bulk {tailStart:N0}, tail {options.Documents - tailStart:N0}").ConfigureAwait(false);

        var report = new BuildReport
        {
            Layout = layout.Name,
            Description = layout.Description,
            Documents = options.Documents,
            Seed = options.Seed,
            TailFraction = options.TailFraction ?? layout.Tail,
            JitterPositions = options.JitterPositions,
            EditShare = options.Edits,
        };
        using LuceneDirectory directory = new MMapDirectory(new DirectoryInfo(options.IndexPath));
        var phase = Stopwatch.StartNew();
        if (layout.SortPassSegments > 0)
        {
            // Bulk into a side index in scan order, then rewrite it newest first as N segments.
            string side = options.IndexPath.TrimEnd('\\', '/') + ".bulk";
            System.IO.Directory.CreateDirectory(side);
            using (LuceneDirectory bulkDirectory = new MMapDirectory(new DirectoryInfo(side)))
            {
                using (var bulkWriter = new IndexWriter(bulkDirectory, Config(options, new TieredMergePolicy())))
                {
                    await AddAsync(bulkWriter, corpus, bulk, null, options, output, cancellationToken).ConfigureAwait(false);
                    bulkWriter.Commit();
                }

                report.BulkSeconds = phase.Elapsed.TotalSeconds;
                phase.Restart();
                using DirectoryReader bulkReader = DirectoryReader.Open(bulkDirectory);
                using var sortWriter = new IndexWriter(directory, Config(options, layout.CreateMergePolicy()));
                foreach (AtomicReader[] group in Groups(bulkReader, layout.SortPassSegments))
                {
                    using var combined = new MultiReader(group, false);
                    sortWriter.AddIndexes(SortingAtomicReader.Wrap(SlowCompositeReaderWrapper.Wrap(combined), Fields.NewestFirst()));
                }

                sortWriter.Commit();
            }

            System.IO.Directory.Delete(side, true);
            report.SortPassSeconds = phase.Elapsed.TotalSeconds;
        }

        using (var writer = new IndexWriter(directory, Config(options, layout.CreateMergePolicy())))
        {
            if (layout.SortPassSegments == 0)
            {
                await AddAsync(writer, corpus, bulk, null, options, output, cancellationToken).ConfigureAwait(false);
                writer.Commit();
                report.BulkSeconds = phase.Elapsed.TotalSeconds;
            }

            phase.Restart();
            int[] tail = [.. Enumerable.Range(tailStart, options.Documents - tailStart)];
            await AddAsync(writer, corpus, tail, options.TailFlushDocuments, options, output, cancellationToken).ConfigureAwait(false);
            writer.Commit();
            report.TailSeconds = phase.Elapsed.TotalSeconds;
            phase.Restart();
        }

        report.TotalSeconds = total.Elapsed.TotalSeconds;
        report.Bytes = new DirectoryInfo(options.IndexPath).EnumerateFiles().Sum(f => f.Length);
        using (DirectoryReader reader = DirectoryReader.Open(directory))
        {
            report.DeletedDocuments = reader.NumDeletedDocs;
            report.Segments = [.. LeafInfo.Describe(reader).Select(l => l.ToString())];
        }

        string json = JsonSerializer.Serialize(report, BenchJson.Options);
        await File.WriteAllTextAsync(Path.Combine(options.IndexPath, "..", $"{Path.GetFileName(options.IndexPath.TrimEnd('\\', '/'))}.build.json"), json, cancellationToken).ConfigureAwait(false);
        await output.WriteLineAsync(json).ConfigureAwait(false);
        return 0;
    }

    private static IndexWriterConfig Config(BuildOptions options, MergePolicy policy) => new(Fields.Version, new SpikeAnalyzer())
    {
        OpenMode = OpenMode.CREATE_OR_APPEND,
        RAMBufferSizeMB = options.RamBufferMb,
        MergePolicy = policy,
    };

    /// <summary>The segments of <paramref name="reader"/> in <paramref name="count"/> groups of about equal size.</summary>
    private static List<AtomicReader[]> Groups(DirectoryReader reader, int count)
    {
        long target = (reader.MaxDoc + count - 1) / count;
        var groups = new List<AtomicReader[]>();
        var current = new List<AtomicReader>();
        long size = 0;
        foreach (AtomicReaderContext leaf in reader.Leaves.OrderByDescending(l => l.AtomicReader.MaxDoc))
        {
            current.Add(leaf.AtomicReader);
            size += leaf.AtomicReader.MaxDoc;
            if (size >= target)
            {
                groups.Add([.. current]);
                current.Clear();
                size = 0;
            }
        }

        if (current.Count > 0)
        {
            groups.Add([.. current]);
        }

        return groups;
    }

    private static async Task AddAsync(IndexWriter writer, Corpus corpus, int[] order, int? reopenEvery, BuildOptions options, TextWriter output, CancellationToken cancellationToken)
    {
        // Producers generate text for fixed blocks of the order; the single consumer adds them in order. With
        // edits on, a position may be followed by the re-add of an earlier document (its original time and seq,
        // a new body), keyed by a "key" term so the old version is deleted.
        const int Block = 4_096;
        int blocks = (order.Length + Block - 1) / Block;
        bool edits = options.Edits > 0;
        var channel = Channel.CreateBounded<Task<Generated[]>>(Environment.ProcessorCount * 2);
        var text = new RealisticText();
        Task producer = Task.Run(async () =>
        {
            for (int b = 0; b < blocks; b++)
            {
                int from = b * Block;
                int to = Math.Min(order.Length, from + Block);
                Task<Generated[]> work = Task.Run(() => Enumerable.Range(from, to - from).Select(k =>
                {
                    int position = order[k];
                    SplitMix rng = SplitMix.For(corpus.Seed, 5, position);
                    string bodyText = text.Body(ref rng);
                    int edited = (int)corpus.EditOf(position, options.Edits);
                    string? editBody = null;
                    if (edited >= 0)
                    {
                        SplitMix editRng = SplitMix.For(corpus.Seed, 8, position);
                        editBody = text.Body(ref editRng);
                    }

                    return new Generated(position, bodyText, edited, editBody);
                }).ToArray(), cancellationToken);
                await channel.Writer.WriteAsync(work, cancellationToken).ConfigureAwait(false);
            }

            channel.Writer.Complete();
        }, cancellationToken);

        var document = new Document();
        var body = new TextField(Fields.Body, string.Empty, Field.Store.YES);
        var conversation = new StringField(Fields.Conversation, string.Empty, Field.Store.NO);
        var sender = new StringField(Fields.Sender, string.Empty, Field.Store.NO);
        var high = new NumericDocValuesField(Fields.ConversationHigh, 0);
        var low = new NumericDocValuesField(Fields.ConversationLow, 0);
        var seq = new NumericDocValuesField(Fields.Seq, 0);
        var time = new NumericDocValuesField(Fields.Time, 0);
        var id = new StoredField(Fields.Id, new byte[16]);
        var key = new StringField(Fields.Key, string.Empty, Field.Store.NO);
        document.Add(body);
        document.Add(conversation);
        document.Add(sender);
        document.Add(high);
        document.Add(low);
        document.Add(seq);
        document.Add(time);
        document.Add(id);
        if (edits)
        {
            document.Add(key);
        }

        byte[] idBytes = new byte[16];
        string[] conversationHex = [.. corpus.ConversationIds.Select(Fields.Hex)];
        (long High, long Low)[] conversationHalves = [.. corpus.ConversationIds.Select(Fields.Split)];

        long added = 0;
        var clock = Stopwatch.StartNew();
        void Set(int position, string bodyText)
        {
            int c = corpus.DocConversation[position];
            body.SetStringValue(bodyText);
            conversation.SetStringValue(conversationHex[c]);
            sender.SetStringValue(corpus.SenderOf(position).ToString("x5", CultureInfo.InvariantCulture));
            high.SetInt64Value(conversationHalves[c].High);
            low.SetInt64Value(conversationHalves[c].Low);
            seq.SetInt64Value(corpus.DocSeq[position]);
            time.SetInt64Value(corpus.FeedTime(position, options.JitterPositions));
            corpus.MessageId(position).TryWriteBytes(idBytes);
            id.SetBytesValue(idBytes);
            key.SetStringValue(Fields.KeyOf(position));
        }

        await foreach (Task<Generated[]> work in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            foreach (Generated g in await work.ConfigureAwait(false))
            {
                Set(g.Position, g.Body);
                writer.AddDocument(document);
                if (g.EditBody is { } editBody)
                {
                    Set(g.Edited, editBody);
                    writer.UpdateDocument(new Term(Fields.Key, Fields.KeyOf(g.Edited)), document);
                }

                added++;
                if (reopenEvery is { } every && added % every == 0)
                {
                    using DirectoryReader reader = DirectoryReader.Open(writer, true);
                }

                if (added % 1_000_000 == 0)
                {
                    await output.WriteLineAsync($"  {added:N0} added, {added / clock.Elapsed.TotalSeconds:N0}/s").ConfigureAwait(false);
                }
            }
        }

        await producer.ConfigureAwait(false);
    }
}

internal sealed record BuildOptions(string Layout, string IndexPath, int Documents, ulong Seed, double? TailFraction, int TailFlushDocuments, double RamBufferMb, double JitterPositions, double Edits);

internal sealed record Generated(int Position, string Body, int Edited, string? EditBody);

internal sealed class BuildReport
{
    public string Layout { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public int Documents { get; set; }

    public ulong Seed { get; set; }

    public double TailFraction { get; set; }

    public double JitterPositions { get; set; }

    public double EditShare { get; set; }

    public int DeletedDocuments { get; set; }

    public double BulkSeconds { get; set; }

    public double SortPassSeconds { get; set; }

    public double TailSeconds { get; set; }

    public double TotalSeconds { get; set; }

    public long Bytes { get; set; }

    public IReadOnlyList<string> Segments { get; set; } = [];
}

internal static class BenchJson
{
    public static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
}
