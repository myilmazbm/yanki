using System.Diagnostics;
using System.Text;
using Lucene.Net.Analysis;
using Lucene.Net.Analysis.Miscellaneous;
using Lucene.Net.Analysis.Standard;
using Lucene.Net.Analysis.TokenAttributes;
using Lucene.Net.Analysis.Tr;
using Xunit.Abstractions;
using Yanki.Search.Analysis;

namespace Yanki.Search.Tests;

/// <summary>
/// The cost of the stemmer on the analysis chain's path (docs/m3-plan.md P20 (ej): no more than a tenth slower), before
/// and after, on generated mixed Turkish and English chat text. A measurement, not a check: it runs only with
/// <c>YANKI_STEM_BENCH=1</c> and writes its numbers to the test output.
/// </summary>
public sealed class StemmerCostMeasurement(ITestOutputHelper output)
{
    private const int Tokens = 400_000;
    private const int Rounds = 7;

    [Fact]
    public void Stem_chain_tokens_per_second_before_and_after()
    {
        if (Environment.GetEnvironmentVariable("YANKI_STEM_BENCH") != "1")
        {
            return;
        }

        TurkishCulture.EnsureAvailable();
        string text = GenerateText(Tokens, seed: 20261201);
        using var exact = new Chain(null);
        using var legacy = new Chain(LegacyTextStemmer.Stem);
        using var current = new Chain(TextStemmer.Stem);
        string[] folded = [.. TextAnalysis.Tokens(text).Select(t => t.Text)];
        output.WriteLine($"text: {text.Length:N0} chars, {folded.Length:N0} tokens, {folded.Distinct(StringComparer.Ordinal).Count():N0} distinct");

        // Warm up every path, then alternate the configurations round by round so drift hits all of them alike.
        _ = Run(exact, text) + Run(legacy, text) + Run(current, text);
        _ = StemAll(folded, LegacyTextStemmer.Stem) + StemAll(folded, TextStemmer.Stem);
        var chain = new Dictionary<string, List<double>> { ["exact"] = [], ["before"] = [], ["after"] = [] };
        var stemmer = new Dictionary<string, List<double>> { ["before"] = [], ["after"] = [] };
        for (int round = 0; round < Rounds; round++)
        {
            chain["exact"].Add(TokensPerSecond(() => Run(exact, text)));
            chain["before"].Add(TokensPerSecond(() => Run(legacy, text)));
            chain["after"].Add(TokensPerSecond(() => Run(current, text)));
            stemmer["before"].Add(TokensPerSecond(() => StemAll(folded, LegacyTextStemmer.Stem)));
            stemmer["after"].Add(TokensPerSecond(() => StemAll(folded, TextStemmer.Stem)));
        }

        foreach ((string label, List<double> values) in chain)
        {
            output.WriteLine($"chain {label}: median {Median(values):N0} tokens/s (rounds: {string.Join(", ", values.Select(v => v.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)))})");
        }

        foreach ((string label, List<double> values) in stemmer)
        {
            output.WriteLine($"stemmer alone {label}: median {Median(values):N0} tokens/s");
        }

        output.WriteLine($"chain after / before: {Median(chain["after"]) / Median(chain["before"]):P1}");

        long allocated = GC.GetAllocatedBytesForCurrentThread();
        StemLexicon lexicon = StemLexicon.Build(TurkishRoots.Nominal, TurkishRoots.Verbal, StemLexicon.Default.Aliases.Select(a => (a.Key, a.Value)));
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        output.WriteLine($"lexicon: {lexicon.RootCount:N0} roots, {lexicon.Aliases.Count} alternations, about {allocated / 1024:N0} KiB allocated to build it");
    }

    private static double TokensPerSecond(Func<int> run)
    {
        long start = Stopwatch.GetTimestamp();
        int count = run();
        return count / Stopwatch.GetElapsedTime(start).TotalSeconds;
    }

    private static double Median(List<double> values)
    {
        double[] sorted = [.. values.Order()];
        return sorted[sorted.Length / 2];
    }

    private static int Run(Chain chain, string text)
    {
        int count = 0;
        using TokenStream stream = chain.GetTokenStream("f", text);
        ICharTermAttribute term = stream.AddAttribute<ICharTermAttribute>();
        stream.Reset();
        while (stream.IncrementToken())
        {
            count += term.Length > 0 ? 1 : 0;
        }

        stream.End();
        return count;
    }

    private static int StemAll(string[] tokens, Func<string, string> stem)
    {
        int length = 0;
        foreach (string token in tokens)
        {
            length += stem(token).Length;
        }

        return tokens.Length + (length & 0);
    }

    // Chat-like text: the example lists' words and forms in Turkish letters (some capitalised, some typed without
    // Turkish letters), English words, numbers and punctuation, about seven Turkish words to three English.
    private static string GenerateText(int tokens, int seed)
    {
        string[] turkish =
        [
            .. (StemmerExampleList.Words + "\n" + StemmerExampleList.HeldOut + "\n" + StemmerExampleList.Common)
                .Split('\n')
                .Where(l => !l.TrimStart().StartsWith('#'))
                .SelectMany(l => l.Replace(":", " ", StringComparison.Ordinal).Split(' ', StringSplitOptions.RemoveEmptyEntries)),
        ];
        string[] english =
        [
            .. """
                the a to of and in is it for on that this we you be will can with are have not please meeting release
                update deadline call email report schedule agenda manager team project customer order invoice status
                issue ticket bug feature sprint task review feedback request approval budget target sales support
                service server client backend frontend database query cache token deploy build branch commit merge
                push pull script test code login password user account admin dashboard document file folder link
                page notes slides draft version backup error warning logs job demo pilot launch roadmap milestone
                tomorrow today yesterday morning afternoon thanks ok sure done fixed broken running waiting priorities
                """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
        ];
        var random = new Random(seed);
        var text = new StringBuilder(tokens * 8);
        for (int i = 0; i < tokens; i++)
        {
            int roll = random.Next(100);
            string word = roll < 70 ? turkish[random.Next(turkish.Length)] : roll < 97 ? english[random.Next(english.Length)] : random.Next(10_000).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (roll < 70 && random.Next(5) == 0)
            {
                word = Ascii(word);
            }

            if (random.Next(12) == 0)
            {
                word = char.ToUpper(word[0], System.Globalization.CultureInfo.GetCultureInfo("tr")) + word[1..];
            }

            text.Append(word).Append(random.Next(10) == 0 ? ". " : " ");
        }

        return text.ToString();
    }

    private static string Ascii(string word) => new([.. word.Select(c => c switch
    {
        'ı' => 'i', 'ş' => 's', 'ğ' => 'g', 'ü' => 'u', 'ö' => 'o', 'ç' => 'c', _ => c,
    })]);

    // The product's chain (TextAnalysis) with the stemmer as a parameter; null: the exact field (no stemmer).
    private sealed class Chain(Func<string, string>? stem) : Analyzer
    {
        protected override TokenStreamComponents CreateComponents(string fieldName, TextReader reader)
        {
            var tokenizer = new StandardTokenizer(TextAnalysis.Version, reader);
            TokenStream stream = new TurkishLowerCaseFilter(tokenizer);
            stream = new ASCIIFoldingFilter(stream);
            if (stem is not null)
            {
                stream = new StemFilter(stream, stem);
            }

            return new TokenStreamComponents(tokenizer, stream);
        }
    }

    private sealed class StemFilter : TokenFilter
    {
        private readonly ICharTermAttribute _term;
        private readonly Func<string, string> _stem;

        public StemFilter(TokenStream input, Func<string, string> stem)
            : base(input)
        {
            _term = AddAttribute<ICharTermAttribute>();
            _stem = stem;
        }

        public override bool IncrementToken()
        {
            if (!m_input.IncrementToken())
            {
                return false;
            }

            string exact = _term.ToString();
            string stem = _stem(exact);
            if (!ReferenceEquals(stem, exact))
            {
                _term.SetEmpty().Append(stem);
            }

            return true;
        }
    }
}
