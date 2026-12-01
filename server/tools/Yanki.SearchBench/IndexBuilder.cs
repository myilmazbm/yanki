using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;

using Lucene.Net.Analysis;
using Lucene.Net.Analysis.TokenAttributes;
using Lucene.Net.Documents;
using Lucene.Net.Index;
using Lucene.Net.Index.Sorter;
using Lucene.Net.Store;

using LuceneDirectory = Lucene.Net.Store.Directory;

namespace Yanki.SearchBench;

/// <summary>
/// Builds one index: the bulk part (the stream's first <c>1 - tail</c> share) in the layout's insertion order,
/// then the tail (the newest messages) in time order with a near-real-time reopen every
/// <see cref="BuildOptions.TailFlushDocuments"/> documents, the way a search node keeps feeding after a rebuild.
/// Text is generated and analyzed on worker threads in stream position order (both analyzer chains run there and
/// the writer only inverts the recorded tokens); one thread adds documents, so the doc id order inside a flushed
/// segment is exactly the insertion order.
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
        DateTime started = DateTime.UtcNow;
        Corpus corpus = Corpus.Create(options.Seed, options.Documents, options.Conversations, options.Users);
        int tailStart = (int)(options.Documents * (1 - (options.TailFraction ?? layout.Tail)));
        int[] bulk = layout.ScanOrder ? corpus.ScanOrder(tailStart) : [.. Enumerable.Range(0, tailStart)];
        double corpusSeconds = total.Elapsed.TotalSeconds;
        await output.WriteLineAsync($"corpus ready in {corpusSeconds:F1} s: {options.Documents:N0} documents, bulk {tailStart:N0}, tail {options.Documents - tailStart:N0}; {Environment.ProcessorCount} processors").ConfigureAwait(false);

        var report = new BuildReport
        {
            Layout = layout.Name,
            Description = layout.Description,
            Documents = options.Documents,
            Conversations = options.Conversations,
            Users = options.Users,
            Seed = options.Seed,
            TailFraction = options.TailFraction ?? layout.Tail,
            JitterPositions = options.JitterPositions,
            EditShare = options.Edits,
            Fields = options.Fields.ToString(),
            RamBufferMb = options.RamBufferMb,
            MaxMergeMb = options.MaxMergeMb,
            Processors = Environment.ProcessorCount,
            StartedUtc = started,
            CorpusSeconds = corpusSeconds,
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
                using var sortWriter = new IndexWriter(directory, Config(options, layout.CreateMergePolicy(options.MaxMergeMb)));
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

        using (var writer = new IndexWriter(directory, Config(options, layout.CreateMergePolicy(options.MaxMergeMb))))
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
            writer.WaitForMerges();
            report.MergeWaitSeconds = phase.Elapsed.TotalSeconds;
        }

        report.TotalSeconds = total.Elapsed.TotalSeconds;
        report.FinishedUtc = DateTime.UtcNow;
        FileInfo[] files = new DirectoryInfo(options.IndexPath).GetFiles();
        report.Bytes = files.Sum(f => f.Length);
        report.BytesByExtension = files
            .GroupBy(f => f.Extension.TrimStart('.'), StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(f => f.Length), StringComparer.Ordinal);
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

    /// <summary>No compound files, so the index's files show what each part of the schema costs.</summary>
    public static IndexWriterConfig Config(BuildOptions options, MergePolicy policy)
    {
        policy.NoCFSRatio = 0;
        return new IndexWriterConfig(Fields.Version, new SpikeAnalyzer())
        {
            OpenMode = OpenMode.CREATE_OR_APPEND,
            RAMBufferSizeMB = options.RamBufferMb,
            MergePolicy = policy,
            UseCompoundFile = false,
        };
    }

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
        // Producers generate and analyze text for fixed blocks of the order; the single consumer adds them in
        // order. With edits on, a position may be followed by the re-add of an earlier document (its original
        // time and seq, a new body), keyed by the message id so the old version is deleted.
        const int Block = 4_096;
        int blocks = (order.Length + Block - 1) / Block;
        var channel = Channel.CreateBounded<Task<Generated[]>>(Environment.ProcessorCount * 2);
        using var analysis = new DocumentAnalysis(options.Fields);
        Task producer = Task.Run(async () =>
        {
            for (int b = 0; b < blocks; b++)
            {
                int from = b * Block;
                int to = Math.Min(order.Length, from + Block);
                Task<Generated[]> work = Task.Run(() => Enumerable.Range(from, to - from).Select(k =>
                {
                    int position = order[k];
                    Analyzed body = analysis.Analyze(corpus.Body(position));
                    int edited = (int)corpus.EditOf(position, options.Edits);
                    Analyzed? editBody = edited >= 0 ? analysis.Analyze(corpus.EditBody(position)) : null;
                    return new Generated(position, body, edited, editBody);
                }).ToArray(), cancellationToken);
                await channel.Writer.WriteAsync(work, cancellationToken).ConfigureAwait(false);
            }

            channel.Writer.Complete();
        }, cancellationToken);

        using var document = new IndexDocument(corpus, options.Fields, options.JitterPositions);
        long added = 0;
        var clock = Stopwatch.StartNew();
        await foreach (Task<Generated[]> work in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            foreach (Generated g in await work.ConfigureAwait(false))
            {
                writer.AddDocument(document.Set(g.Position, g.Body));
                if (g.EditBody is { } editBody)
                {
                    writer.UpdateDocument(document.KeyTerm(g.Edited), document.Set(g.Edited, editBody));
                }

                added++;
                if (reopenEvery is { } every && added % every == 0)
                {
                    using DirectoryReader reader = DirectoryReader.Open(writer, true);
                }

                if (added % 10_000_000 == 0)
                {
                    await output.WriteLineAsync($"  {DateTime.UtcNow:HH:mm:ss} {added:N0} added, {added / clock.Elapsed.TotalSeconds:N0}/s").ConfigureAwait(false);
                }
            }
        }

        await producer.ConfigureAwait(false);
    }
}

/// <summary>Both analyzer chains, run on a worker thread; the writer replays the recorded tokens.</summary>
internal sealed class DocumentAnalysis(FieldOptions fields) : IDisposable
{
    private readonly SpikeAnalyzer _exact = new();
    private readonly StemAnalyzer _stem = new();

    public void Dispose()
    {
        _exact.Dispose();
        _stem.Dispose();
    }

    public Analyzed Analyze(string text)
    {
        (string[] terms, int[] increments) = Tokens(_exact, Fields.Body, text);
        (string[] stems, int[] stemIncrements) = fields.Stem == "none" ? ([], []) : Tokens(_stem, Fields.Stem, text);
        return new Analyzed(text, terms, increments, stems, stemIncrements);
    }

    public static (string[] Terms, int[] Increments) Tokens(Analyzer analyzer, string field, string text)
    {
        var terms = new List<string>(24);
        var increments = new List<int>(24);
        using TokenStream stream = analyzer.GetTokenStream(field, text);
        ICharTermAttribute term = stream.AddAttribute<ICharTermAttribute>();
        IPositionIncrementAttribute increment = stream.AddAttribute<IPositionIncrementAttribute>();
        stream.Reset();
        while (stream.IncrementToken())
        {
            terms.Add(term.ToString());
            increments.Add(increment.PositionIncrement);
        }

        stream.End();
        return ([.. terms], [.. increments]);
    }
}

/// <summary>
/// One reusable Lucene document with the second step's schema (see <see cref="FieldOptions"/>): body (folded,
/// positions, stored), stem, conversation id as a term and as doc values (two 64-bit halves and the conversation's
/// dense number), sender, seq, time, the stored 16-byte message id and the message id as an update key.
/// </summary>
internal sealed class IndexDocument : IDisposable
{
    private readonly Corpus _corpus;
    private readonly double _jitter;
    private readonly Document _document = new();
    private readonly Field _body;
    private readonly ReplayTokenStream _bodyTokens = new();
    private readonly ReplayTokenStream _stemTokens = new();
    private readonly StringField _conversation = new(Fields.Conversation, string.Empty, Field.Store.NO);
    private readonly StringField _sender = new(Fields.Sender, string.Empty, Field.Store.NO);
    private readonly NumericDocValuesField _high = new(Fields.ConversationHigh, 0);
    private readonly NumericDocValuesField _low = new(Fields.ConversationLow, 0);
    private readonly NumericDocValuesField _number = new(Fields.ConversationNumber, 0);
    private readonly NumericDocValuesField _seq = new(Fields.Seq, 0);
    private readonly NumericDocValuesField _time = new(Fields.Time, 0);
    private readonly StoredField _id = new(Fields.Id, new byte[16]);
    private readonly StringField _key = new(Fields.Key, string.Empty, Field.Store.NO);
    private readonly byte[] _idBytes = new byte[16];
    private readonly string[] _conversationHex;
    private readonly (long High, long Low)[] _conversationHalves;

    public IndexDocument(Corpus corpus, FieldOptions fields, double jitter)
    {
        _corpus = corpus;
        _jitter = jitter;
        var bodyType = new FieldType
        {
            IsIndexed = true,
            IsTokenized = true,
            IsStored = fields.StoreBody,
            OmitNorms = !fields.Norms,
            IndexOptions = fields.BodyPositions ? IndexOptions.DOCS_AND_FREQS_AND_POSITIONS : IndexOptions.DOCS_ONLY,
        };
        bodyType.Freeze();
        _body = new Field(Fields.Body, string.Empty, bodyType);
        _document.Add(_body);
        if (fields.Stem != "none")
        {
            var stemType = new FieldType
            {
                IsIndexed = true,
                IsTokenized = true,
                IsStored = false,
                OmitNorms = !fields.Norms,
                IndexOptions = fields.Stem == "positions" ? IndexOptions.DOCS_AND_FREQS_AND_POSITIONS : IndexOptions.DOCS_ONLY,
            };
            stemType.Freeze();
            _document.Add(new Field(Fields.Stem, _stemTokens, stemType));
        }

        _document.Add(_conversation);
        _document.Add(_sender);
        _document.Add(_high);
        _document.Add(_low);
        _document.Add(_number);
        _document.Add(_seq);
        _document.Add(_time);
        _document.Add(_id);
        if (fields.Key)
        {
            _document.Add(_key);
        }

        _conversationHex = [.. corpus.ConversationIds.Select(Fields.Hex)];
        _conversationHalves = [.. corpus.ConversationIds.Select(Fields.Split)];
    }

    public void Dispose()
    {
        _bodyTokens.Dispose();
        _stemTokens.Dispose();
    }

    public Term KeyTerm(long position) => new(Fields.Key, Fields.KeyOf(_corpus.MessageId(position)));

    public Document Set(long position, Analyzed analyzed)
    {
        int c = _corpus.ConversationOf(position);
        _body.SetStringValue(analyzed.Text);
        _bodyTokens.Set(analyzed.Terms, analyzed.Increments);
        _body.SetTokenStream(_bodyTokens);
        _stemTokens.Set(analyzed.Stems, analyzed.StemIncrements);
        _conversation.SetStringValue(_conversationHex[c]);
        _sender.SetStringValue(_corpus.SenderOf(position).ToString("x5", CultureInfo.InvariantCulture));
        _high.SetInt64Value(_conversationHalves[c].High);
        _low.SetInt64Value(_conversationHalves[c].Low);
        _number.SetInt64Value(c);
        _seq.SetInt64Value(_corpus.SeqOf(position));
        _time.SetInt64Value(_corpus.FeedTime(position, _jitter));
        Guid id = _corpus.MessageId(position);
        id.TryWriteBytes(_idBytes);
        _id.SetBytesValue(_idBytes);
        _key.SetStringValue(Fields.KeyOf(id));
        return _document;
    }
}

/// <summary>Replays tokens recorded by an analyzer chain on another thread.</summary>
internal sealed class ReplayTokenStream : TokenStream
{
    private readonly ICharTermAttribute _term;
    private readonly IPositionIncrementAttribute _increment;
    private string[] _terms = [];
    private int[] _increments = [];
    private int _at;

    public ReplayTokenStream()
    {
        _term = AddAttribute<ICharTermAttribute>();
        _increment = AddAttribute<IPositionIncrementAttribute>();
    }

    public void Set(string[] terms, int[] increments)
    {
        _terms = terms;
        _increments = increments;
        _at = 0;
    }

    public override bool IncrementToken()
    {
        if (_at >= _terms.Length)
        {
            return false;
        }

        ClearAttributes();
        _term.SetEmpty().Append(_terms[_at]);
        _increment.PositionIncrement = _increments[_at];
        _at++;
        return true;
    }

    public override void Reset()
    {
        base.Reset();
        _at = 0;
    }
}

internal sealed record BuildOptions(
    string Layout,
    string IndexPath,
    int Documents,
    ulong Seed,
    double? TailFraction,
    int TailFlushDocuments,
    double RamBufferMb,
    double JitterPositions,
    double Edits,
    int Conversations,
    int Users,
    FieldOptions Fields,
    double MaxMergeMb);

internal sealed record Analyzed(string Text, string[] Terms, int[] Increments, string[] Stems, int[] StemIncrements);

internal sealed record Generated(int Position, Analyzed Body, int Edited, Analyzed? EditBody);

internal sealed class BuildReport
{
    public string Layout { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public int Documents { get; set; }

    public int Conversations { get; set; }

    public int Users { get; set; }

    public ulong Seed { get; set; }

    public double TailFraction { get; set; }

    public double JitterPositions { get; set; }

    public double EditShare { get; set; }

    public string Fields { get; set; } = string.Empty;

    public double RamBufferMb { get; set; }

    public double MaxMergeMb { get; set; }

    public int Processors { get; set; }

    public DateTime StartedUtc { get; set; }

    public DateTime FinishedUtc { get; set; }

    public int DeletedDocuments { get; set; }

    public double CorpusSeconds { get; set; }

    public double BulkSeconds { get; set; }

    public double SortPassSeconds { get; set; }

    public double TailSeconds { get; set; }

    public double MergeWaitSeconds { get; set; }

    public double TotalSeconds { get; set; }

    public long Bytes { get; set; }

    public IReadOnlyDictionary<string, long> BytesByExtension { get; set; } = new Dictionary<string, long>();

    public IReadOnlyList<string> Segments { get; set; } = [];
}

internal static class BenchJson
{
    public static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
}
