using System.Diagnostics;
using System.Globalization;
using System.Text;

using Lucene.Net.Index;
using Lucene.Net.Store;
using Lucene.Net.Util;

using LuceneDirectory = Lucene.Net.Store.Directory;

namespace Yanki.SearchBench;

/// <summary>
/// Runs every (access profile, query, form) cell against one index, single-threaded and closed-loop, and writes
/// one tab-separated line per cell: latency percentiles (µs, the whole query including building the access maps
/// and the filter), the work counters of the query (segments visited, backward windows, term seeks, postings read,
/// documents accepted; exact and independent of machine load) and the result fingerprint. The reference form runs
/// first in every cell (once, timed once); every other form's result must equal it, or the line says MISMATCH.
/// <c>--no-ref</c> leaves the reference out (a repeat pass is checked against the first pass's reference by the
/// analysis script); a pass named <c>cold*</c> runs each form twice, once each, without the reference.
/// </summary>
internal static class QueryBench
{
    public static async Task<int> RunAsync(QueryOptions options, TextWriter output, CancellationToken cancellationToken)
    {
        DateTime started = DateTime.UtcNow;
        Corpus corpus = Corpus.Create(options.Seed, options.Documents, options.Conversations, options.Users);
        IReadOnlyList<AccessProfile> profiles = AccessProfiles.Create(corpus, options.Profiles);
        var numbers = new Dictionary<Guid, int>(corpus.ConversationIds.Length);
        for (int c = 0; c < corpus.ConversationIds.Length; c++)
        {
            numbers[corpus.ConversationIds[c]] = c;
        }

        using LuceneDirectory directory = new MMapDirectory(new DirectoryInfo(options.IndexPath));
        long opening = Stopwatch.GetTimestamp();
        using DirectoryReader reader = DirectoryReader.Open(directory);
        double openSeconds = Stopwatch.GetElapsedTime(opening).TotalSeconds;

        // A cold pass takes the segment descriptions and the query mix from an identical copy (--mix-index), so
        // nothing of the measured index is read before the first query.
        using LuceneDirectory? mixDirectory = options.MixIndexPath is { } mixPath ? new MMapDirectory(new DirectoryInfo(mixPath)) : null;
        using DirectoryReader? mixReader = mixDirectory is null ? null : DirectoryReader.Open(mixDirectory);
        var open = Stopwatch.StartNew();
        IReadOnlyList<LeafInfo> leaves = LeafInfo.Describe(mixReader ?? reader);
        double describeSeconds = open.Elapsed.TotalSeconds;
        var engine = new QueryEngine(reader, leaves, numbers) { GapShare = options.GapShare };
        IReadOnlyList<QuerySpec> mix = QueryMix.Create(mixReader ?? reader, corpus);
        if (options.Queries.Count > 0)
        {
            mix = [.. mix.Where(q => options.Queries.Contains(q.Name))];
        }

        string index = Path.GetFileName(options.IndexPath.TrimEnd('\\', '/'));
        if (options.GapShare > 0)
        {
            // Simulated deletions change the conversation form's work, so these rows are kept apart from the index's.
            index += string.Create(CultureInfo.InvariantCulture, $"-gap{options.GapShare}");
        }

        var head = new StringBuilder();
        head.AppendLine(CultureInfo.InvariantCulture, $"# {started:O} index {index}: {reader.MaxDoc:N0} docs ({reader.NumDocs:N0} live), {leaves.Count} segments; reader open {openSeconds:F1} s, segment scan {describeSeconds:F1} s; {Environment.ProcessorCount} processors, affinity 0x{Affinity():X}; pass {options.Pass}");
        foreach (AccessProfile p in profiles)
        {
            head.AppendLine(CultureInfo.InvariantCulture, $"# profile {p.Name}: {p.Conversations.Length} scopes ({p.Pruned} left out: nothing visible), visible {p.VisibleDocuments:N0} ({p.Share(reader.MaxDoc):P4}); spread {Selection.Spread(p, leaves.Count):N0}; prep {Prep(p, numbers)}");
        }

        foreach (QuerySpec q in mix)
        {
            head.AppendLine(CultureInfo.InvariantCulture, $"# query {q}; df {string.Join(" / ", q.Clauses.Select(c => DocFreq(reader, c).ToString(CultureInfo.InvariantCulture)))}");
            if (q.Typo && mixReader is null)
            {
                string typo = q.Clauses[0].Terms[0];
                string[] expansions = engine.Expand(typo, typo.Length >= 6 ? 2 : 1, 1, 50);
                head.AppendLine(CultureInfo.InvariantCulture, $"# typo {q.Name}: {expansions.Length} expansions, df {DocFreq(reader, Clause.AnyOf(Fields.Body, [typo, .. expansions]))}: {string.Join(' ', expansions.Take(12))}");
            }
        }

        head.AppendLine("index\tpass\tprofile\tscopes\tvisible\tquery\tkind\tdf\tform\tn\tp50_us\tp90_us\tp99_us\tmax_us\tleaves\twindows\tseeks\tpostings\taccepted\tresult\tcheck");
        await output.WriteAsync(head.ToString()).ConfigureAwait(false);
        if (options.OutputPath is { } path)
        {
            await File.AppendAllTextAsync(path, head.ToString(), cancellationToken).ConfigureAwait(false);
        }

        foreach (AccessProfile profile in profiles)
        {
            foreach (QuerySpec query in mix)
            {
                var lines = new StringBuilder();
                long df = query.Clauses.Min(c => DocFreq(reader, c));
                Key? cursor = Cursor(engine, query, profile, options.K);
                string? reference = null;
                bool cold = options.Pass.StartsWith("cold", StringComparison.Ordinal);
                foreach (string form in options.NoReference || cold ? options.Forms : options.Forms.Prepend("ref"))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (cold)
                    {
                        // Against a cold cache: the first run of the cell and the run right after it, each once.
                        for (int run = 1; run <= 2; run++)
                        {
                            long t0 = Stopwatch.GetTimestamp();
                            QueryResult r = Execute(engine, form, query, profile, options.K, cursor);
                            double us = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                            string sig = r.Signature();
                            reference ??= sig;
                            Counters cc = r.Counters;
                            lines.AppendLine(string.Create(CultureInfo.InvariantCulture,
                                $"{index}	{options.Pass}-{run}	{profile.Name}	{profile.Conversations.Length}	{profile.VisibleDocuments}	{query.Name}	{query.Kind}	{df}	{form}	1	{us:F0}	{us:F0}	{us:F0}	{us:F0}	{cc.Leaves}	{cc.Windows}	{cc.Seeks}	{cc.Postings}	{cc.Accepted}	{sig}	{(sig == reference ? "ok" : "MISMATCH")}"));
                        }

                        continue;
                    }

                    (List<double> samples, QueryResult result) = Measure(engine, form, query, profile, options, cursor);
                    string signature = result.Signature();
                    reference ??= signature;
                    string check = signature == reference ? "ok" : "MISMATCH";
                    Counters c = result.Counters;
                    lines.AppendLine(string.Create(CultureInfo.InvariantCulture,
                        $"{index}\t{options.Pass}\t{profile.Name}\t{profile.Conversations.Length}\t{profile.VisibleDocuments}\t{query.Name}\t{query.Kind}\t{df}\t{form}\t{samples.Count}\t{Pct(samples, 0.50):F0}\t{Pct(samples, 0.90):F0}\t{Pct(samples, 0.99):F0}\t{samples[^1]:F0}\t{c.Leaves}\t{c.Windows}\t{c.Seeks}\t{c.Postings}\t{c.Accepted}\t{signature}\t{check}"));
                }

                await output.WriteAsync(lines.ToString()).ConfigureAwait(false);
                if (options.OutputPath is { } file)
                {
                    await File.AppendAllTextAsync(file, lines.ToString(), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        return 0;
    }

    /// <summary>
    /// Runs a cell: a first run (warm-up; page faults and JIT), then measured runs. A cell whose first run takes
    /// more than 2 s is measured once more; more than 0.3 s, three times; otherwise at least
    /// <see cref="QueryOptions.MinIterations"/> times and up to the budget. The reference form is timed once.
    /// </summary>
    private static (List<double> Samples, QueryResult Result) Measure(QueryEngine engine, string form, QuerySpec query, AccessProfile profile, QueryOptions options, Key? cursor)
    {
        var samples = new List<double>();
        long first = Stopwatch.GetTimestamp();
        QueryResult result = Execute(engine, form, query, profile, options.K, cursor);
        TimeSpan firstTime = Stopwatch.GetElapsedTime(first);
        if (form == "ref")
        {
            samples.Add(firstTime.TotalMicroseconds);
            return (samples, result);
        }

        int minimum = firstTime > TimeSpan.FromSeconds(2) ? 1 : firstTime > TimeSpan.FromMilliseconds(300) ? 3 : options.MinIterations;
        int warmup = minimum < options.MinIterations ? 0 : options.Warmup - 1;
        for (int i = 0; i < warmup; i++)
        {
            Execute(engine, form, query, profile, options.K, cursor);
        }

        var budget = Stopwatch.StartNew();
        while (samples.Count < minimum || (samples.Count < options.MaxIterations && budget.Elapsed < options.CellBudget))
        {
            long start = Stopwatch.GetTimestamp();
            result = Execute(engine, form, query, profile, options.K, cursor);
            samples.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
        }

        samples.Sort();
        return (samples, result);
    }

    /// <summary>One timed query of the mix: a plain search, or a typo-tolerant pair, from the cursor if any.</summary>
    public static QueryResult Execute(QueryEngine engine, string form, QuerySpec query, AccessProfile profile, int k, Key? cursor)
    {
        var request = new SearchRequest(query.Clauses, profile, k, query.ExactFirst, cursor);
        QueryResult first = engine.Run(form, request);
        if (!query.Typo || first.Keys.Length >= QueryMix.FewResults)
        {
            return first;
        }

        string typo = query.Clauses[0].Terms[0];
        string[] expansions = engine.Expand(typo, typo.Length >= 6 ? 2 : 1, 1, 50);
        QueryResult second = engine.Run(form, request with { Clauses = [Clause.AnyOf(Fields.Body, [typo, .. expansions])] });
        Counters a = first.Counters;
        Counters b = second.Counters;
        return new QueryResult(second.Keys, new Counters
        {
            Leaves = a.Leaves + b.Leaves,
            Windows = a.Windows + b.Windows,
            Seeks = a.Seeks + b.Seeks,
            Postings = a.Postings + b.Postings,
            Accepted = a.Accepted + b.Accepted,
        });
    }

    /// <summary>The cursor of a later page: the last key of the previous page, by the reference form.</summary>
    private static Key? Cursor(QueryEngine engine, QuerySpec query, AccessProfile profile, int k)
    {
        Key? cursor = null;
        for (int page = 1; page < query.Page; page++)
        {
            QueryResult r = engine.Run("ref", new SearchRequest(query.Clauses, profile, k, query.ExactFirst, cursor));
            if (r.Keys.Length == 0)
            {
                break;
            }

            cursor = r.Keys[^1];
        }

        return cursor;
    }

    /// <summary>What the scope list costs before any posting is read: the two maps and the sorted term list (µs, median of 5).</summary>
    private static string Prep(AccessProfile profile, Dictionary<Guid, int> numbers)
    {
        double Time(Action action)
        {
            var runs = new List<double>();
            for (int i = 0; i < 6; i++)
            {
                long start = Stopwatch.GetTimestamp();
                action();
                runs.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
            }

            runs.RemoveAt(0);
            runs.Sort();
            return runs[runs.Count / 2];
        }

        double halves = Time(() =>
        {
            var map = new Dictionary<(long, long), int>(profile.Conversations.Length);
            for (int i = 0; i < profile.Conversations.Length; i++)
            {
                map[Fields.Split(profile.Conversations[i])] = i;
            }
        });
        double dense = Time(() =>
        {
            var map = new Dictionary<long, int>(profile.Conversations.Length);
            for (int i = 0; i < profile.Conversations.Length; i++)
            {
                map[numbers[profile.Conversations[i]]] = i;
            }
        });
        double sorted = Time(() =>
        {
            string[] hex = [.. profile.Conversations.Select(Fields.Hex)];
            Array.Sort(hex, StringComparer.Ordinal);
            _ = hex.Select(h => new BytesRef(h)).ToArray();
        });
        return string.Create(CultureInfo.InvariantCulture, $"halves map {halves:F0} µs, dense map {dense:F0} µs, sorted terms {sorted:F0} µs; request ~{profile.Conversations.Length * 34L / 1024:N0} KiB (16 B id + two 8 B seqs + framing per scope)");
    }

    public static long Affinity() => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() ? (long)Process.GetCurrentProcess().ProcessorAffinity : 0;

    private static long DocFreq(DirectoryReader reader, Clause clause) => clause.Kind switch
    {
        ClauseKind.AnyOf => clause.Terms.Sum(t => (long)reader.DocFreq(new Term(clause.Field, t))),
        _ => clause.Terms.Min(t => (long)reader.DocFreq(new Term(clause.Field, t))),
    };

    /// <summary>For each target document frequency, the letters-only term whose df is closest in log scale.</summary>
    public static IReadOnlyList<(string Term, int DocFreq)> PickTerms(DirectoryReader reader, IReadOnlyList<double> targets)
    {
        var best = new (string Term, int DocFreq, double Distance)[targets.Count];
        for (int i = 0; i < best.Length; i++)
        {
            best[i] = (string.Empty, 0, double.MaxValue);
        }

        Terms terms = MultiFields.GetTerms(reader, Fields.Body);
        TermsEnum termsEnum = terms.GetEnumerator();
        while (termsEnum.MoveNext())
        {
            string text = termsEnum.Term.Utf8ToString();
            if (text.Length < 4 || !text.All(char.IsAsciiLetterLower))
            {
                continue;
            }

            int df = termsEnum.DocFreq;
            for (int i = 0; i < targets.Count; i++)
            {
                double distance = Math.Abs(Math.Log((double)df / reader.MaxDoc / targets[i]));
                if (distance < best[i].Distance)
                {
                    best[i] = (text, df, distance);
                }
            }
        }

        return [.. best.Select(b => (b.Term, b.DocFreq))];
    }

    private static double Pct(List<double> sorted, double q) => sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(q * sorted.Count) - 1)];
}

internal sealed record QueryOptions(
    string IndexPath,
    int Documents,
    ulong Seed,
    int Conversations,
    int Users,
    IReadOnlyList<string> Profiles,
    IReadOnlyList<string> Queries,
    IReadOnlyList<string> Forms,
    int K,
    int Warmup,
    int MinIterations,
    int MaxIterations,
    TimeSpan CellBudget,
    string Pass,
    bool NoReference,
    string? MixIndexPath,
    string? OutputPath,
    double GapShare = 0);
