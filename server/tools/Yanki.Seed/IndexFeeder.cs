using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Yanki.Core.Configuration;
using Yanki.Core.Search;
using Yanki.Data;
using Yanki.Data.Search;
using Yanki.Search;
using Yanki.Search.Feed;
using Yanki.Search.Hosting;
using Yanki.Search.Rebuild;
using Yanki.SearchBench;

namespace Yanki.Seed;

/// <summary>
/// The messages of an <c>--index-only</c> seed, in time order: position <c>i</c> of the stream is the i-th message in
/// time. Each position draws its conversation with probability proportional to the messages the conversation still has
/// to send (a Fenwick tree over the plan's counts), so every conversation ends at exactly its planned count, which is the
/// <c>last_seq</c> the seed wrote, and the conversations' messages interleave at random. Deterministic for one plan.
/// </summary>
internal sealed class IndexStream
{
    private readonly long[] _tree;
    private readonly int _top;
    private readonly long[] _next;
    private SplitMix _rng;

    public IndexStream(SeedPlan plan)
    {
        int n = plan.ConversationCount;
        _tree = new long[n + 1];
        _next = new long[n];
        for (int c = 0; c < n; c++)
        {
            long count = plan.MessageCount(c);
            Total += count;
            _tree[c + 1] += count;
            int parent = c + 1 + ((c + 1) & -(c + 1));
            if (parent <= n)
            {
                _tree[parent] += _tree[c + 1];
            }
        }

        _top = n == 0 ? 0 : 1 << (31 - int.LeadingZeroCount(n));
        Remaining = Total;
        _rng = SplitMix.For(plan.Parameters.Seed, 21);
    }

    public long Total { get; }

    public long Remaining { get; private set; }

    /// <summary>The next message's conversation and seq; false at the end.</summary>
    public bool Next(out int conversation, out long seq)
    {
        if (Remaining == 0)
        {
            conversation = -1;
            seq = 0;
            return false;
        }

        long target = Math.Min((long)(_rng.NextDouble() * Remaining), Remaining - 1);
        int index = 0;
        for (int step = _top; step > 0; step >>= 1)
        {
            int probe = index + step;
            if (probe < _tree.Length && _tree[probe] <= target)
            {
                index = probe;
                target -= _tree[probe];
            }
        }

        // index is the 0-based conversation; take one message from it.
        conversation = index;
        for (int i = index + 1; i < _tree.Length; i += i & -i)
        {
            _tree[i]--;
        }

        Remaining--;
        seq = ++_next[index];
        return true;
    }
}

/// <summary>
/// The rebuild's source for <c>yanki-seed index</c>: <see cref="ReadForRebuildAsync"/> returns the generated messages
/// (ids in time order, UUIDv7 layout: the message's millisecond, then its stream position), everything else is the
/// product's SQL reader, so the catch-up after the scan and the live feed read SQL as in production.
/// </summary>
internal sealed class GeneratedFeedReader : ISearchFeedReader, IDisposable
{
    private static readonly RealisticText Text = new();

    private readonly ISearchFeedReader _sql;
    private readonly SeedPlan _plan;
    private readonly SeedIds _ids;
    private readonly DateTime _from;
    private readonly double _msPerMessage;
    private readonly double _fileFraction;
    private readonly CancellationTokenSource _stop = new();
    private Channel<SearchFeedPage>? _pages;
    private Task? _producer;
    private Guid? _last;

    public GeneratedFeedReader(ISearchFeedReader sql, SeedPlan plan, SeedIds ids, DateTime from, DateTime to, double fileFraction = 0)
    {
        _fileFraction = fileFraction;
        _sql = sql;
        _plan = plan;
        _ids = ids;
        _from = from;
        Stream = new IndexStream(plan);
        _msPerMessage = Stream.Total == 0 ? 0 : (to - from).TotalMilliseconds / Stream.Total;
    }

    public IndexStream Stream { get; }

    public long Generated { get; private set; }

    /// <summary>Generated documents that are file messages (m4-search-files, <c>--file-fraction</c>).</summary>
    public long Files { get; private set; }

    public Task<SearchFeedPage> ReadNewMessagesAsync(Guid? afterMessageId, TimeSpan settleMargin, int limit, CancellationToken cancellationToken) =>
        _sql.ReadNewMessagesAsync(afterMessageId, settleMargin, limit, cancellationToken);

    public Task<SearchChangePage> ReadChangesAsync(long afterChangeId, TimeSpan gapMargin, int limit, CancellationToken cancellationToken) =>
        _sql.ReadChangesAsync(afterChangeId, gapMargin, limit, cancellationToken);

    public async Task<SearchFeedPage> ReadForRebuildAsync(Guid? afterMessageId, int limit, CancellationToken cancellationToken)
    {
        if (afterMessageId != _last)
        {
            throw new InvalidOperationException("The generated scan is read once, in order.");
        }

        if (_pages is null)
        {
            _pages = Channel.CreateBounded<SearchFeedPage>(new BoundedChannelOptions(8) { SingleReader = true, SingleWriter = true });
            _producer = Task.Run(() => ProduceAsync(Math.Max(limit, 1), _stop.Token), CancellationToken.None);
        }

        if (await _pages.Reader.WaitToReadAsync(cancellationToken) && _pages.Reader.TryRead(out SearchFeedPage? page))
        {
            _last = page.LastMessageId;
            return page;
        }

        await _producer!;
        return new SearchFeedPage([], [], null);
    }

    public static Guid MessageId(long unixMs, long position)
    {
        Span<byte> bytes = stackalloc byte[16];
        bytes[0] = (byte)(unixMs >> 40);
        bytes[1] = (byte)(unixMs >> 32);
        BinaryPrimitives.WriteUInt32BigEndian(bytes[2..], (uint)unixMs);
        bytes[6] = 0x70;
        bytes[7] = 0;
        bytes[8] = 0x80;
        for (int k = 15; k >= 9; k--)
        {
            bytes[k] = (byte)position;
            position >>= 8;
        }

        return new Guid(bytes, bigEndian: true);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }

    private async Task ProduceAsync(int limit, CancellationToken cancellationToken)
    {
        ChannelWriter<SearchFeedPage> writer = _pages!.Writer;
        try
        {
            ulong seed = _plan.Parameters.Seed;
            long fromMs = new DateTimeOffset(_from).ToUnixTimeMilliseconds();
            long position = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                // The stream is sequential; the bodies depend only on the position, so they are written in parallel
                // (the generator must not be what limits the product's rebuild rate).
                var drawn = new List<(int Conversation, long Seq)>(limit);
                while (drawn.Count < limit && Stream.Next(out int conversation, out long seq))
                {
                    drawn.Add((conversation, seq));
                }

                if (drawn.Count == 0)
                {
                    break;
                }

                long first = position;
                var page = new SearchDocument[drawn.Count];
                Parallel.For(0, drawn.Count, new ParallelOptions { CancellationToken = cancellationToken }, k =>
                {
                    long at = first + k;
                    (int conversation, long seq) = drawn[k];
                    long ms = fromMs + (long)((at + 0.5) * _msPerMessage);
                    ReadOnlySpan<int> members = _plan.MembersOf(conversation);
                    SplitMix pick = SplitMix.For(seed, 22, at);
                    int sender = members[pick.NextInt(members.Length)];
                    SplitMix body = SplitMix.For(seed, 23, at);
                    page[k] = new SearchDocument(
                        MessageId(ms, at),
                        _ids.Conversation(conversation),
                        seq,
                        _ids.User(sender),
                        DateTime.UnixEpoch.AddMilliseconds(ms),
                        null,
                        Text.Body(ref body),
                        _fileFraction > 0 ? FileNames.Attachments(seed, at, _fileFraction) : null);
                });
                position += drawn.Count;
                List<SearchDocument> documents = [.. page];
                Files += documents.Count(d => d.Attachments is not null);

                Generated = position;
                await writer.WriteAsync(new SearchFeedPage(documents, [], documents[^1].MessageId), cancellationToken);
            }

            writer.TryComplete();
        }
        catch (Exception ex)
        {
            writer.TryComplete(ex);
            throw;
        }
    }
}

/// <summary>
/// <c>yanki-seed index</c>: builds the search index of an <c>--index-only</c> seed with the product's own
/// <see cref="SearchRebuilder"/> (format, settled cursor, <c>current</c>, feed state and rebuild record are the
/// product's), reading the generated messages instead of <c>messages</c> and SQL for everything else.
/// </summary>
internal static class IndexFeeder
{
    public static async Task<int> RunAsync(SeedDatabase database, SeedArguments arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        string? directory = arguments.String("--index-dir");
        string? reportPath = arguments.String("--report");
        int rowsPerSecond = arguments.Int("--rows-per-second", 0);
        int batch = arguments.Int("--feed-batch", new SearchOptions().FeedBatchSize);
        double fileFraction = arguments.Double("--file-fraction", 0);
        arguments.String("--connection");
        List<string> unused = [.. arguments.Unused()];
        if (unused.Count > 0 || directory is null || !Path.IsPathFullyQualified(directory) || fileFraction is < 0 or > 1)
        {
            await error.WriteLineAsync(unused.Count > 0
                ? $"Unknown option(s) for 'index': {string.Join(", ", unused)}."
                : "--index-dir <fully qualified directory> is required; --file-fraction is 0 to 1.");
            return 2;
        }

        SeedState state = await database.RequireMarkedAsync(cancellationToken);
        if (state.Parameters is null || state.Phase < SeedPhase.Done || state.Anchor is not { } anchor)
        {
            await error.WriteLineAsync("The seed is not complete; run 'run' first.");
            return 2;
        }

        SeedParameters parameters = SeedParameters.FromJson(state.Parameters);
        if (!parameters.IndexOnly)
        {
            await error.WriteLineAsync("'index' builds the index of an --index-only seed; this seed wrote its messages to SQL (use the product's rebuild).");
            return 2;
        }

        SeedPlan plan = SeedPlan.Build(parameters);
        var ids = new SeedIds(state.MarkerId);

        var options = new SearchOptions { IndexDirectory = directory, RebuildRowsPerSecond = rowsPerSecond, FeedBatchSize = batch };
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(new LineLoggerProvider(output)).SetMinimumLevel(LogLevel.Information));
        services.AddSingleton<IMeterFactory, ToolMeterFactory>();
        services.AddSingleton(Options.Create(options));
        services.AddYankiSearchIndex(new EmptyConfiguration());
        await using ServiceProvider provider = services.BuildServiceProvider();
        ISearchIndexEngine engine = provider.GetRequiredService<ISearchIndexEngine>();
        var connections = new SqlConnectionSource(Options.Create(new DatabaseOptions { ConnectionString = database.ConnectionString }));

        var root = new SearchIndexRoot(directory);
        root.EnsureCreated();
        using IDisposable? rebuildLock = root.TryLockRebuild();
        if (rebuildLock is null)
        {
            await error.WriteLineAsync("A rebuild already holds this index directory.");
            return 2;
        }

        // The stream spans the seed's history up to an hour before its anchor: every id is below the rebuild's bound.
        DateTime from = anchor - TimeSpan.FromDays(parameters.Days);
        DateTime to = anchor - TimeSpan.FromHours(1);
        using var reader = new GeneratedFeedReader(new SqlSearchFeedReader(connections), plan, ids, from, to, fileFraction);
        var rebuilder = new SearchRebuilder(
            engine,
            reader,
            new SqlSearchNodeSql(connections),
            TimeProvider.System,
            null,
            provider.GetService<ILogger<SearchRebuilder>>())
        {
            RowsPerSecond = rowsPerSecond,
        };

        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"index: {reader.Stream.Total:N0} messages of {plan.ConversationCount:N0} conversations into {Path.GetFileName(directory)} (batch {batch})"));
        var clock = Stopwatch.StartNew();
        TimeSpan lastReport = TimeSpan.Zero;
        long lastCount = 0;
        RebuildResult result = await rebuilder.RebuildAsync(
            root,
            rebuildLock,
            SearchFeedSettings.From(options),
            TimeSpan.FromHours(options.ChangeRetentionHours),
            scanned =>
            {
                TimeSpan now = clock.Elapsed;
                if (now - lastReport >= TimeSpan.FromSeconds(60))
                {
                    double rate = (scanned - lastCount) / (now - lastReport).TotalSeconds;
                    output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"  {scanned:N0} / {reader.Stream.Total:N0} ({100.0 * scanned / Math.Max(1, reader.Stream.Total):F1} %), {rate:N0} docs/s in the last minute, {now.TotalMinutes:F1} min, working set {Environment.WorkingSet / (double)(1L << 30):F1} GB"));
                    lastReport = now;
                    lastCount = scanned;
                }
            },
            cancellationToken);
        clock.Stop();

        long? bytes = root.MeasureBytes(result.Generation);
        var report = new IndexReport(
            result.Generation,
            result.DocumentCount,
            reader.Stream.Total,
            plan.ConversationCount,
            result.StartedAt,
            result.CompletedAt,
            clock.Elapsed.TotalSeconds,
            result.DocumentCount / Math.Max(1, clock.Elapsed.TotalSeconds),
            bytes,
            batch,
            rowsPerSecond,
            Environment.ProcessorCount,
            reader.Files);
        string json = JsonSerializer.Serialize(report, IndexReportJson.Default.IndexReport);
        if (reportPath is not null)
        {
            await File.WriteAllTextAsync(reportPath, json, cancellationToken);
        }

        await output.WriteLineAsync(json);
        return 0;
    }

    private sealed class ToolMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options);
            lock (_meters)
            {
                _meters.Add(meter);
            }

            return meter;
        }

        public void Dispose()
        {
            foreach (Meter meter in _meters)
            {
                meter.Dispose();
            }
        }
    }

    private sealed class EmptyConfiguration : IConfiguration
    {
        public string? this[string key]
        {
            get => null;
            set { }
        }

        public IEnumerable<IConfigurationSection> GetChildren() => [];

        public IChangeToken GetReloadToken() => NullChangeToken.Instance;

        public IConfigurationSection GetSection(string key) => throw new NotSupportedException();
    }

    private sealed class NullChangeToken : IChangeToken
    {
        public static readonly NullChangeToken Instance = new();

        public bool HasChanged => false;

        public bool ActiveChangeCallbacks => false;

        public IDisposable RegisterChangeCallback(Action<object?> callback, object? state) => new Nothing();

        private sealed class Nothing : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private sealed class LineLoggerProvider(TextWriter output) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new LineLogger(output, categoryName);

        public void Dispose()
        {
        }

        private sealed class LineLogger(TextWriter output, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel))
                {
                    return;
                }

                string name = category[(category.LastIndexOf('.') + 1)..];
                lock (output)
                {
                    output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  [{DateTime.UtcNow:HH:mm:ss}Z {logLevel} {name} {eventId.Id}] {formatter(state, exception)}"));
                    if (exception is not null)
                    {
                        output.WriteLine("    " + exception.GetType().Name + ": " + exception.Message);
                    }
                }
            }
        }
    }
}

/// <summary>What <c>yanki-seed index</c> writes at the end.</summary>
internal sealed record IndexReport(
    string Generation,
    long Documents,
    long Generated,
    int Conversations,
    DateTime StartedAt,
    DateTime CompletedAt,
    double Seconds,
    double DocumentsPerSecond,
    long? Bytes,
    int FeedBatch,
    int RowsPerSecond,
    int ProcessorCount,
    long FileMessages);

[System.Text.Json.Serialization.JsonSerializable(typeof(IndexReport))]
[System.Text.Json.Serialization.JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class IndexReportJson : System.Text.Json.Serialization.JsonSerializerContext;

/// <summary>
/// The file messages of <c>yanki-seed index --file-fraction x</c> (m4-search-files): position <c>at</c> of the stream is a
/// file message with probability x; it keeps its generated body as its caption (so the text of the index is the same
/// as without files, and the existing queries compare like with like) and carries one attachment (70 %), two (20 %) or
/// three (10 %), each named from a small vocabulary of file words, a separator, sometimes a year or a number, and an
/// extension (<c>rapor_2026.xlsx</c>, <c>Toplantı Tutanağı-3.docx</c>). Deterministic for one seed and position.
/// </summary>
internal static class FileNames
{
    private static readonly string[] Words =
    [
        "rapor", "bütçe", "sunum", "fatura", "sözleşme", "teklif", "tutanak", "toplantı", "plan", "liste", "özet", "taslak",
        "form", "çizelge", "analiz", "proje", "satış", "maliyet", "envanter", "bordro", "kampanya", "şartname", "ihale",
        "tasarım", "ekran", "görüntü", "fotoğraf", "kayıt", "yedek", "döküm", "belge", "dilekçe", "onay", "rehber",
        "kılavuz", "müşteri", "tedarikçi", "sipariş", "stok", "hedef", "performans", "denetim", "risk", "eğitim", "takvim",
        "final", "revize", "yeni", "eski", "son",
    ];

    private static readonly (string Extension, string MediaType)[] Types =
    [
        ("pdf", "application/pdf"),
        ("docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document"),
        ("xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
        ("pptx", "application/vnd.openxmlformats-officedocument.presentationml.presentation"),
        ("png", "image/png"),
        ("jpg", "image/jpeg"),
        ("zip", "application/zip"),
        ("txt", "text/plain"),
    ];

    private static readonly string[] Separators = ["_", "-", " ", "."];

    /// <summary>The attachments of position <paramref name="at"/>, or null when it is a text message.</summary>
    public static IReadOnlyList<SearchAttachment>? Attachments(ulong seed, long at, double fraction)
    {
        SplitMix rng = SplitMix.For(seed, 24, at);
        if (rng.NextDouble() >= fraction)
        {
            return null;
        }

        double count = rng.NextDouble();
        var files = new SearchAttachment[count < 0.7 ? 1 : count < 0.9 ? 2 : 3];
        for (int i = 0; i < files.Length; i++)
        {
            var name = new System.Text.StringBuilder();
            int words = 1 + rng.NextInt(3);
            string separator = Separators[rng.NextInt(Separators.Length)];
            for (int w = 0; w < words; w++)
            {
                string word = Words[rng.NextInt(Words.Length)];
                name.Append(w == 0 ? char.ToUpper(word[0], CultureInfo.GetCultureInfo("tr-TR")) + word[1..] : separator + word);
            }

            double suffix = rng.NextDouble();
            if (suffix < 0.3)
            {
                name.Append(separator).Append(2020 + rng.NextInt(7));
            }
            else if (suffix < 0.45)
            {
                name.Append('-').Append(1 + rng.NextInt(20));
            }

            (string extension, string mediaType) = Types[rng.NextInt(Types.Length)];
            name.Append('.').Append(extension);
            files[i] = new SearchAttachment(name.ToString(), mediaType, 1_000 + rng.NextInt(5_000_000));
        }

        return files;
    }
}
