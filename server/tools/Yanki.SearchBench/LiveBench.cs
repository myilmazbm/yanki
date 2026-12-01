using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;

using Lucene.Net.Index;
using Lucene.Net.Store;

using Yanki.Seed;

using LuceneDirectory = Lucene.Net.Store.Directory;

namespace Yanki.SearchBench;

/// <summary>
/// Queries while the feed writes (docs/m3-plan.md section 6: 20 queries/s open loop while the index takes the
/// 700 messages/s live feed). Opens a writer on an existing index and never commits: at the end the writer rolls
/// back, so the index on disk is the one the static passes measured. Phases: quiet (queries only), feed (the live
/// rate with edits and deletes), burst (a catch-up rate that drives merges), feed again. Queries are scheduled at
/// fixed instants and run on the thread pool; latency is from the scheduled instant to completion (queueing
/// included). A reopen thread refreshes the near-real-time reader every <c>--reopen-ms</c>; merges are logged with
/// their start, end and size, and every query records how many merges were running when it started.
/// </summary>
internal static class LiveBench
{
    private static readonly string[] Profiles = ["member-100", "member-1000", "heavy-1000", "quiet-1000", "member-20000"];
    private static readonly string[] Queries = ["t10", "t1", "t01", "s1", "x10", "a2", "p2", "f1", "t001"];

    public static async Task<int> RunAsync(LiveOptions options, TextWriter output, CancellationToken cancellationToken)
    {
        double totalSeconds = (options.QuietMinutes + options.FeedMinutes + options.BurstMinutes + options.FeedMinutes) * 60;
        int extra = (int)((options.FeedRate * options.FeedMinutes * 2 * 60) + (options.BurstRate * options.BurstMinutes * 60) + 1_000_000);
        Corpus corpus = Corpus.Create(options.Seed, options.Documents, options.Conversations, options.Users, extra);
        IReadOnlyList<AccessProfile> profiles = AccessProfiles.Create(corpus, Profiles);
        var numbers = new Dictionary<Guid, int>(corpus.ConversationIds.Length);
        for (int c = 0; c < corpus.ConversationIds.Length; c++)
        {
            numbers[corpus.ConversationIds[c]] = c;
        }

        using LuceneDirectory directory = new MMapDirectory(new DirectoryInfo(options.IndexPath));
        var merges = new MergeLog();
        var config = new IndexWriterConfig(Fields.Version, new SpikeAnalyzer())
        {
            OpenMode = OpenMode.APPEND,
            RAMBufferSizeMB = 64,
            MergePolicy = new LogByteSizeMergePolicy { NoCFSRatio = 0 },
            UseCompoundFile = false,
            MergeScheduler = merges,
        };
        using var writer = new IndexWriter(directory, config);
        var cache = new Dictionary<object, LeafInfo>();
        DirectoryReader first = DirectoryReader.Open(writer, true);
        var state = new State(first, new QueryEngine(first, LeafInfo.Describe(first, cache), numbers));
        IReadOnlyList<QuerySpec> mix = QueryMix.Create(first, corpus);
        var cells = new List<(AccessProfile Profile, QuerySpec Query, long Df)>();
        foreach (AccessProfile p in profiles)
        {
            foreach (QuerySpec q in mix.Where(q => Queries.Contains(q.Name)))
            {
                // The rule sees the typo-tolerant second query's expansions (the first query finds little).
                long df = q.Typo
                    ? state.Engine.Expand(q.Clauses[0].Terms[0], q.Clauses[0].Terms[0].Length >= 6 ? 2 : 1, 1, 50).Sum(t => (long)first.DocFreq(new Term(Fields.Body, t)))
                    : q.Clauses.Min(c => (long)first.DocFreq(new Term(c.Field, c.Terms[0])));
                cells.Add((p, q, df));
            }
        }

        var clock = Stopwatch.StartNew();
        string Phase(double s) =>
            s < options.QuietMinutes * 60 ? "quiet"
            : s < (options.QuietMinutes + options.FeedMinutes) * 60 ? "feed"
            : s < (options.QuietMinutes + options.FeedMinutes + options.BurstMinutes) * 60 ? "burst"
            : "feed2";

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var refreshes = new ConcurrentQueue<(double At, double Ms, int Segments)>();
        Task refresh = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(options.ReopenMs, CancellationToken.None).ConfigureAwait(false);
                long start = Stopwatch.GetTimestamp();
                State current = state;
                DirectoryReader? next = DirectoryReader.OpenIfChanged(current.Reader, writer, true);
                if (next is null)
                {
                    continue;
                }

                var engine = new QueryEngine(next, LeafInfo.Describe(next, cache), numbers);
                state = new State(next, engine);
                current.Reader.DecRef();
                refreshes.Enqueue((clock.Elapsed.TotalSeconds, Stopwatch.GetElapsedTime(start).TotalMilliseconds, next.Leaves.Count));
            }
        }, CancellationToken.None);

        long fed = 0;
        long edits = 0;
        long deletes = 0;

        // Each request carries the scopes' last seq as of the moment it is made (P18 (f)), so what the feed adds
        // is visible to the queries that follow; the feed publishes each conversation's last seq after adding.
        int[] lastSeq = (int[])corpus.MessageCount.Clone();
        Task feed = Task.Run(() => Feed(writer, corpus, options, clock, Phase, lastSeq, stop.Token, ref fed, ref edits, ref deletes), CancellationToken.None);

        var records = new ConcurrentQueue<string>();
        var running = new List<Task>();
        double interval = 1.0 / options.Qps;
        int count = (int)(totalSeconds * options.Qps);
        for (int i = 0; i < count && !cancellationToken.IsCancellationRequested; i++)
        {
            double due = i * interval;
            double wait = due - clock.Elapsed.TotalSeconds;
            if (wait > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(wait), cancellationToken).ConfigureAwait(false);
            }

            (AccessProfile profile, QuerySpec query, long df) = cells[i % cells.Count];
            string phase = Phase(due);
            int mergesAtStart = merges.Running;
            running.Add(Task.Run(() =>
            {
                State s = state;
                while (!s.Reader.TryIncRef())
                {
                    s = state;
                }

                try
                {
                    AccessProfile now = Current(profile, lastSeq);
                    string form = Selection.Choose(df, now, s.Reader.MaxDoc, s.Reader.Leaves.Count, options.K);
                    QueryResult result = QueryBench.Execute(s.Engine, form, query, now, options.K, null);
                    double latency = (clock.Elapsed.TotalSeconds - due) * 1e6;
                    records.Enqueue(string.Create(CultureInfo.InvariantCulture,
                        $"{due:F3}\t{phase}\t{profile.Name}\t{query.Name}\t{form}\t{latency:F0}\t{mergesAtStart}\t{merges.RunningMb:F0}\t{result.Counters.Postings}\t{result.Keys.Length}"));
                }
                finally
                {
                    s.Reader.DecRef();
                }
            }, CancellationToken.None));
        }

        await Task.WhenAll(running).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        await feed.ConfigureAwait(false);
        await refresh.ConfigureAwait(false);
        writer.Rollback();
        state.Reader.DecRef();

        // Files a mapped reader still held when the rollback deleted them stay behind on Windows; a second writer
        // that rolls back at once removes every file the last commit does not reference.
        using (var cleaner = new IndexWriter(directory, new IndexWriterConfig(Fields.Version, new SpikeAnalyzer()) { OpenMode = OpenMode.APPEND }))
        {
            cleaner.Rollback();
        }

        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"# live {Path.GetFileName(options.IndexPath.TrimEnd('\\', '/'))} {DateTime.UtcNow:O}: quiet {options.QuietMinutes} min, feed {options.FeedMinutes} min at {options.FeedRate}/s, burst {options.BurstMinutes} min at {options.BurstRate}/s, feed again; {options.Qps} queries/s; edits {options.EditShare:P1}, deletes {options.DeleteShare:P1} of sent messages; reopen every {options.ReopenMs} ms; {Environment.ProcessorCount} processors, affinity 0x{QueryBench.Affinity():X}; rolled back");
        text.AppendLine(CultureInfo.InvariantCulture, $"# fed {fed:N0} messages, {edits:N0} edits, {deletes:N0} deletes");
        foreach ((double at, double ms, int segments) in refreshes)
        {
            if (ms > 50)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"# slow reopen at {at:F1} s: {ms:F0} ms, {segments} segments");
            }
        }

        text.AppendLine(CultureInfo.InvariantCulture, $"# reopens {refreshes.Count}, p50 {Pct([.. refreshes.Select(r => r.Ms)], 0.5):F1} ms, max {refreshes.Select(r => r.Ms).DefaultIfEmpty().Max():F0} ms");
        foreach (string m in merges.Done)
        {
            text.AppendLine("# merge " + m);
        }

        text.AppendLine("due_s\tphase\tprofile\tquery\tform\tlatency_us\tmerges\tmerging_mb\tpostings\tresults");
        foreach (string r in records.OrderBy(r => double.Parse(r[..r.IndexOf('\t', StringComparison.Ordinal)], CultureInfo.InvariantCulture)))
        {
            text.AppendLine(r);
        }

        await File.WriteAllTextAsync(options.OutputPath, text.ToString(), cancellationToken).ConfigureAwait(false);
        await output.WriteLineAsync(text.ToString()[..Math.Min(text.Length, 4_000)]).ConfigureAwait(false);
        return 0;
    }

    /// <summary>The profile as a request made now would carry it: every scope's last seq read at this moment.</summary>
    private static AccessProfile Current(AccessProfile profile, int[] lastSeq)
    {
        long[] last = new long[profile.Numbers.Length];
        long visible = 0;
        for (int i = 0; i < last.Length; i++)
        {
            last[i] = Volatile.Read(ref lastSeq[profile.Numbers[i]]);
            visible += Math.Max(0, last[i] - profile.FromSeq[i] + 1);
        }

        return profile with { LastSeq = last, VisibleDocuments = visible };
    }

    private static void Feed(IndexWriter writer, Corpus corpus, LiveOptions options, Stopwatch clock, Func<double, string> phase, int[] lastSeq, CancellationToken stop, ref long fed, ref long edits, ref long deletes)
    {
        using var analysis = new DocumentAnalysis(FieldOptions.Default);
        using var document = new IndexDocument(corpus, FieldOptions.Default, 1_000);
        long position = corpus.Documents;
        var deleted = new HashSet<long>();
        var rng = SplitMix.For(options.Seed, 30, 0);
        double credit = 0;
        double last = clock.Elapsed.TotalSeconds;
        while (!stop.IsCancellationRequested)
        {
            double now = clock.Elapsed.TotalSeconds;
            string p = phase(now);
            double rate = p == "quiet" ? 0 : p == "burst" ? options.BurstRate : options.FeedRate;
            credit = Math.Min(credit + ((now - last) * rate), rate);
            last = now;
            int batch = (int)credit;
            if (batch == 0)
            {
                Thread.Sleep(10);
                continue;
            }

            credit -= batch;
            long from = position;
            Analyzed[] bodies = new Analyzed[batch];
            Parallel.For(0, batch, i => bodies[i] = analysis.Analyze(corpus.Body(from + i)));
            for (int i = 0; i < batch; i++)
            {
                writer.AddDocument(document.Set(position, bodies[i]));
                Volatile.Write(ref lastSeq[corpus.ConversationOf(position)], corpus.SeqOf(position));
                double roll = rng.NextDouble();
                if (roll < options.EditShare + options.DeleteShare)
                {
                    long lag = Math.Clamp((long)Math.Exp(rng.NextDouble() * Math.Log(position)), 1, position);
                    long target = position - lag;
                    if (!deleted.Contains(target))
                    {
                        if (roll < options.EditShare)
                        {
                            writer.UpdateDocument(document.KeyTerm(target), document.Set(target, analysis.Analyze(corpus.EditBody(position))));
                            edits++;
                        }
                        else
                        {
                            writer.DeleteDocuments(document.KeyTerm(target));
                            deleted.Add(target);
                            deletes++;
                        }
                    }
                }

                position++;
                fed++;
            }
        }
    }

    private static double Pct(List<double> values, double q)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        values.Sort();
        return values[Math.Min(values.Count - 1, (int)Math.Ceiling(q * values.Count) - 1)];
    }

    private sealed record State(DirectoryReader Reader, QueryEngine Engine);

    /// <summary>The default merge scheduler, logging each merge's start, end and size.</summary>
    private sealed class MergeLog : ConcurrentMergeScheduler
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private int _running;
        private long _runningBytes;

        public int Running => Volatile.Read(ref _running);

        public double RunningMb => Interlocked.Read(ref _runningBytes) / 1048576.0;

        public ConcurrentQueue<string> Done { get; } = new();

        protected override void DoMerge(MergePolicy.OneMerge merge)
        {
            long bytes = merge.TotalBytesSize;
            double start = _clock.Elapsed.TotalSeconds;
            Interlocked.Increment(ref _running);
            Interlocked.Add(ref _runningBytes, bytes);
            try
            {
                base.DoMerge(merge);
            }
            finally
            {
                Interlocked.Decrement(ref _running);
                Interlocked.Add(ref _runningBytes, -bytes);
                Done.Enqueue(string.Create(CultureInfo.InvariantCulture,
                    $"{start:F1}..{_clock.Elapsed.TotalSeconds:F1} s: {merge.Segments.Count} segments, {merge.TotalDocCount:N0} docs, {bytes / 1048576.0:F0} MB"));
            }
        }
    }
}

internal sealed record LiveOptions(
    string IndexPath,
    int Documents,
    ulong Seed,
    int Conversations,
    int Users,
    double QuietMinutes,
    double FeedMinutes,
    double BurstMinutes,
    double FeedRate,
    double BurstRate,
    double Qps,
    double EditShare,
    double DeleteShare,
    int ReopenMs,
    int K,
    string OutputPath);
