using System.Globalization;

using Lucene.Net.Index;
using Lucene.Net.Search;

using Yanki.Seed;

namespace Yanki.SearchBench;

internal static class Program
{
    /// <summary>The second step's population (the top of the plan's scale); the first step used 200,000 / 20,000.</summary>
    public const int DefaultConversations = 500_000;

    public const int DefaultUsers = 50_000;

    private const string Usage = """
        yanki-searchbench - search spike (docs/m3-plan.md section 4, m3-search-spike; not a product)

        Commands:
          sample  [--seed n] [--count n]                       Prints generated bodies and their token statistics.
          build   --layout <name> --index <dir> [--docs n] [--seed n] [--tail x] [--tail-flush n] [--ram-mb n]
                  [--jitter n] [--edits x] [--conversations n] [--users n] [--fields opts] [--max-merge-mb n]
                  Fields: comma list of no-store, no-positions, no-stem, stem-positions, norms, no-key (default:
                  stored body with positions, stem field with documents only, no norms, message id key).
                  Layouts: feed-log-nrt, feed-tiered-nrt, feed-sorted-nrt (tail 1), feed-log, feed-tiered,
                  feed-sorted, scan-tiered, scan-sorted (tail 0.01). --jitter moves each message's time by up to n
                  stream positions either way; --edits re-adds that share of earlier messages with their time.
          query   --index <dir> [--docs n] [--seed n] [--conversations n] [--users n] [--profiles a,b] [--queries a,b]
                  [--forms a,b] [--k n] [--warmup n] [--min n] [--max n] [--budget-ms n] [--pass x] [--no-ref true]
                  [--mix-index <dir>] [--out <file>] [--gap-share x]
                  Forms: dv, dvn, bitset, conv (the reference form ref always runs first). Queries: the mix of
                  QueryMix (names t10 ... gx2). --gap-share simulates deleted messages for conv's counting stop.
          live    --index <dir> [--docs n] [--quiet-min x] [--feed-min x] [--burst-min x] [--feed-rate n] [--burst-rate n]
                  [--qps n] [--edit-share x] [--delete-share x] [--reopen-ms n] --out <file>
                  Queries (forms by the selection rule) while a writer feeds, edits and deletes; rolls back at the end.
          clauses                                              Shows the BooleanQuery clause limit.
          product-mix --index <generation dir of the product's index> [--out mix.json] [--seed n] [--sample n]
                  The product measurement's query mix (m3-measure): words by df tier from the index, texts as typed.

        Defaults: --docs 30000000 --seed 1 --tail (layout's) --tail-flush 2000 --ram-mb 256 --conversations 500000 --users 50000 --jitter 0 --edits 0 --k 50 --warmup 3 --min 10
                  --max 200 --budget-ms 1500 --pass a; all profiles, all queries, all forms.
        """;

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args.Length == 0)
        {
            Console.WriteLine(Usage);
            return 2;
        }

        var named = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 1; i + 1 < args.Length; i += 2)
        {
            named[args[i]] = args[i + 1];
        }

        string Get(string name, string fallback) => named.TryGetValue(name, out string? v) ? v : fallback;
        int Int(string name, int fallback) => int.Parse(Get(name, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
        double Dbl(string name, double fallback) => double.Parse(Get(name, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
        IReadOnlyList<string> List(string name, IReadOnlyList<string> fallback) =>
            named.TryGetValue(name, out string? v) ? v.Split(',', StringSplitOptions.RemoveEmptyEntries) : fallback;

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };

        ulong seed = ulong.Parse(Get("--seed", "1"), CultureInfo.InvariantCulture);
        int documents = Int("--docs", 30_000_000);
        switch (args[0])
        {
            case "sample":
                return Sample(seed, Int("--count", 200_000));
            case "build":
                return await IndexBuilder.RunAsync(
                    new BuildOptions(
                        Get("--layout", string.Empty),
                        Get("--index", string.Empty),
                        documents,
                        seed,
                        named.TryGetValue("--tail", out string? tail) ? double.Parse(tail, CultureInfo.InvariantCulture) : null,
                        Int("--tail-flush", 2_000),
                        Int("--ram-mb", 256),
                        double.Parse(Get("--jitter", "0"), CultureInfo.InvariantCulture),
                        double.Parse(Get("--edits", "0"), CultureInfo.InvariantCulture),
                        Int("--conversations", DefaultConversations),
                        Int("--users", DefaultUsers),
                        FieldOptions.Parse(Get("--fields", string.Empty)),
                        double.Parse(Get("--max-merge-mb", "0"), CultureInfo.InvariantCulture)),
                    Console.Out,
                    cancel.Token).ConfigureAwait(false);
            case "query":
                return await QueryBench.RunAsync(
                    new QueryOptions(
                        Get("--index", string.Empty),
                        documents,
                        seed,
                        Int("--conversations", DefaultConversations),
                        Int("--users", DefaultUsers),
                        List("--profiles", AccessProfiles.Default),
                        List("--queries", []),
                        List("--forms", QueryEngine.Forms),
                        Int("--k", 50),
                        Int("--warmup", 3),
                        Int("--min", 10),
                        Int("--max", 200),
                        TimeSpan.FromMilliseconds(Int("--budget-ms", 1_500)),
                        Get("--pass", "a"),
                        Get("--no-ref", "false") == "true",
                        named.TryGetValue("--mix-index", out string? mixIndex) ? mixIndex : null,
                        named.TryGetValue("--out", out string? output) ? output : null,
                        double.Parse(Get("--gap-share", "0"), CultureInfo.InvariantCulture)),
                    Console.Out,
                    cancel.Token).ConfigureAwait(false);
            case "live":
                return await LiveBench.RunAsync(
                    new LiveOptions(
                        Get("--index", string.Empty),
                        documents,
                        seed,
                        Int("--conversations", DefaultConversations),
                        Int("--users", DefaultUsers),
                        Dbl("--quiet-min", 5),
                        Dbl("--feed-min", 8),
                        Dbl("--burst-min", 4),
                        Dbl("--feed-rate", 700),
                        Dbl("--burst-rate", 10_000),
                        Dbl("--qps", 20),
                        Dbl("--edit-share", 0.02),
                        Dbl("--delete-share", 0.005),
                        Int("--reopen-ms", 1_000),
                        Int("--k", 50),
                        Get("--out", "live.tsv")),
                    Console.Out,
                    cancel.Token).ConfigureAwait(false);
            case "clauses":
                return Clauses();
            case "product-mix":
                return ProductMix.Run(Get("--index", string.Empty), Get("--out", "mix.json"), seed, Int("--sample", 200_000));
            default:
                Console.WriteLine(Usage);
                return 2;
        }
    }

    private static int Sample(ulong seed, int count)
    {
        var text = new RealisticText();
        var analyzer = new SpikeAnalyzer();
        var frequency = new Dictionary<string, int>(StringComparer.Ordinal);
        long tokens = 0;
        long units = 0;
        var lengths = new List<int>(count);
        for (int i = 0; i < count; i++)
        {
            SplitMix rng = SplitMix.For(seed, 5, i);
            string body = text.Body(ref rng);
            units += body.Length;
            lengths.Add(body.Length);
            if (i < 15)
            {
                Console.WriteLine(body.Length > 160 ? body[..160] + "..." : body);
            }

            using var stream = analyzer.GetTokenStream(Fields.Body, body);
            var term = stream.AddAttribute<Lucene.Net.Analysis.TokenAttributes.ICharTermAttribute>();
            stream.Reset();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (stream.IncrementToken())
            {
                tokens++;
                string t = term.ToString();
                if (seen.Add(t))
                {
                    frequency[t] = frequency.GetValueOrDefault(t) + 1;
                }
            }

            stream.End();
        }

        lengths.Sort();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{count:N0} bodies: length p50 {lengths[count / 2]}, p90 {lengths[count * 9 / 10]}, p99 {lengths[count * 99 / 100]}, mean {(double)units / count:F1}; {tokens:N0} tokens ({(double)tokens / count:F1}/body); {frequency.Count:N0} distinct terms; vocabulary {text.VocabularySize} lemmas"));
        Console.WriteLine("most frequent terms by document frequency:");
        foreach ((string t, int df) in frequency.OrderByDescending(kv => kv.Value).Take(40))
        {
            Console.Write(string.Create(CultureInfo.InvariantCulture, $"{t} {100.0 * df / count:F2}%  "));
        }

        Console.WriteLine();
        int[] tiers = [frequency.Count(kv => kv.Value >= count / 10), frequency.Count(kv => kv.Value >= count / 100), frequency.Count(kv => kv.Value >= count / 1000), frequency.Count(kv => kv.Value == 1)];
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"terms with df >= 10 %: {tiers[0]}, >= 1 %: {tiers[1]}, >= 0.1 %: {tiers[2]}; seen once: {tiers[3]:N0}"));
        return 0;
    }

    private static int Clauses()
    {
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"BooleanQuery.MaxClauseCount = {BooleanQuery.MaxClauseCount}"));
        var query = new BooleanQuery();
        try
        {
            for (int i = 0; i < 1_025; i++)
            {
                query.Add(new TermQuery(new Term(Fields.Conversation, i.ToString("x32", CultureInfo.InvariantCulture))), Occur.SHOULD);
            }

            Console.WriteLine("1,025 clauses accepted");
        }
        catch (BooleanQuery.TooManyClausesException e)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"clause {query.Clauses.Count + 1} refused: {e.GetType().Name}"));
        }

        return 0;
    }
}
