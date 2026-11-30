using System.Diagnostics;
using System.Globalization;
using System.Text;

using Lucene.Net.Index;
using Lucene.Net.Store;

using LuceneDirectory = Lucene.Net.Store.Directory;

namespace Yanki.SearchBench;

/// <summary>
/// Runs every (access profile, term, form) cell against one index, single-threaded and closed-loop, and writes
/// one tab-separated line per cell: latency percentiles (µs, whole query including building the access map and
/// the filter), the work counters of the query (segments visited, postings read, postings accepted; these are
/// exact and do not depend on machine load) and the result fingerprint, which must be the same for every exact
/// form and every layout.
/// </summary>
internal static class QueryBench
{
    public static async Task<int> RunAsync(QueryOptions options, TextWriter output, CancellationToken cancellationToken)
    {
        Corpus corpus = Corpus.Create(options.Seed, options.Documents);
        IReadOnlyList<AccessProfile> profiles = AccessProfiles.Create(corpus, options.Profiles);
        using LuceneDirectory directory = new MMapDirectory(new DirectoryInfo(options.IndexPath));
        using DirectoryReader reader = DirectoryReader.Open(directory);
        IReadOnlyList<LeafInfo> leaves = LeafInfo.Describe(reader);
        IReadOnlyList<(string Term, int DocFreq)> terms = options.Terms.Count > 0
            ? [.. options.Terms.Select(t => (t, reader.DocFreq(new Term(Fields.Body, t))))]
            : PickTerms(reader, [0.10, 0.01, 0.001, 0.0001]);
        var engine = new QueryEngine(reader, leaves);

        var lines = new StringBuilder();
        lines.AppendLine(CultureInfo.InvariantCulture, $"# index {options.IndexPath}: {reader.MaxDoc:N0} docs, {leaves.Count} segments; {DateTime.UtcNow:O}");
        foreach (AccessProfile p in profiles)
        {
            lines.AppendLine(CultureInfo.InvariantCulture, $"# profile {p.Name}: {p.Conversations.Length} conversations, visible {p.VisibleDocuments:N0} ({p.Share(corpus.Documents):P3})");
        }

        foreach ((string term, int df) in terms)
        {
            lines.AppendLine(CultureInfo.InvariantCulture, $"# term {term}: df {df:N0} ({(double)df / reader.MaxDoc:P3})");
        }

        lines.AppendLine("layout\tprofile\tterm\tdf\tform\tn\tp50_us\tp90_us\tp99_us\tmax_us\tleaves\twindows\tpostings\taccepted\tresult");
        await output.WriteAsync(lines.ToString()).ConfigureAwait(false);
        string layout = Path.GetFileName(options.IndexPath.TrimEnd('\\', '/'));

        var file = new StringBuilder(lines.ToString());
        foreach (AccessProfile profile in profiles)
        {
            foreach ((string term, int df) in terms)
            {
                string? reference = null;
                foreach (string form in options.Forms)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Warm-up inside the cell (first-touch page faults, JIT); a cell whose query takes more than
                    // half a second gets one warm-up run and three measured runs.
                    var samples = new List<double>();
                    long first = Stopwatch.GetTimestamp();
                    QueryResult result = engine.Run(form, term, profile, options.K);
                    bool slow = Stopwatch.GetElapsedTime(first) > TimeSpan.FromMilliseconds(500);
                    for (int i = 1; i < (slow ? 1 : options.Warmup); i++)
                    {
                        engine.Run(form, term, profile, options.K);
                    }

                    int minimum = slow ? 3 : options.MinIterations;
                    var budget = Stopwatch.StartNew();
                    while (samples.Count < minimum
                        || (samples.Count < options.MaxIterations && budget.Elapsed < options.CellBudget))
                    {
                        long start = Stopwatch.GetTimestamp();
                        result = engine.Run(form, term, profile, options.K);
                        samples.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
                    }

                    samples.Sort();
                    string signature = result.Signature();
                    if (form != "builtin")
                    {
                        reference ??= signature;
                        if (signature != reference)
                        {
                            signature += " MISMATCH";
                        }
                    }

                    string line = string.Create(CultureInfo.InvariantCulture,
                        $"{layout}\t{profile.Name}\t{term}\t{df}\t{form}\t{samples.Count}\t{Pct(samples, 0.50):F0}\t{Pct(samples, 0.90):F0}\t{Pct(samples, 0.99):F0}\t{samples[^1]:F0}\t{result.Counters.Leaves}\t{result.Counters.Windows}\t{result.Counters.Postings}\t{result.Counters.Accepted}\t{signature}");
                    file.AppendLine(line);
                    await output.WriteLineAsync(line).ConfigureAwait(false);
                }
            }
        }

        if (options.OutputPath is { } path)
        {
            await File.AppendAllTextAsync(path, file.ToString(), cancellationToken).ConfigureAwait(false);
        }

        return 0;
    }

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
    IReadOnlyList<string> Profiles,
    IReadOnlyList<string> Terms,
    IReadOnlyList<string> Forms,
    int K,
    int Warmup,
    int MinIterations,
    int MaxIterations,
    TimeSpan CellBudget,
    string? OutputPath);
