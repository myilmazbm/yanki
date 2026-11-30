using System.Globalization;

using Lucene.Net.Analysis;
using Lucene.Net.Analysis.Standard;
using Lucene.Net.Analysis.Tr;
using Lucene.Net.Index;

namespace Yanki.SearchBench;

/// <summary>
/// One query of the mix, written before measuring (docs/m3-plan.md section 6): clauses and ordering, plus two
/// behaviours on top of a plain search. <see cref="Page"/> &gt; 1 is a later page: the cursor is the last key of
/// the previous page (computed with the reference form) and only the last page is timed. <see cref="Typo"/>: the
/// clauses are a misspelled term; when the first query finds fewer than <see cref="QueryMix.FewResults"/> results,
/// a second query runs with the term's typo-tolerant expansions (K9), and the time is both together.
/// </summary>
internal sealed record QuerySpec(string Name, string Kind, Clause[] Clauses, bool ExactFirst = false, int Page = 1, bool Typo = false)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{Name} [{Kind}]: {string.Join(" AND ", Clauses.Select(c => c.ToString()))}{(ExactFirst ? " exact-first" : string.Empty)}{(Page > 1 ? $" page {Page}" : string.Empty)}{(Typo ? " typo-tolerant" : string.Empty)}");
}

/// <summary>
/// Builds the query mix from the index and a sample of generated bodies: single terms by document frequency tier
/// (10 % down to 0.001 %), stemmed words (an inflected surface form whose stem's df is near the tier and at least
/// 1.5 times its own: stemming merges forms), exact-first ordering,
/// conjunctions of 2, 4 and 16 terms, phrases of 2 and 3 words, misspellings and later pages. Deterministic for
/// one index and seed.
/// </summary>
internal static class QueryMix
{
    public const int FewResults = 10;

    public static IReadOnlyList<QuerySpec> Create(DirectoryReader reader, Corpus corpus, int sample = 300_000)
    {
        long n = reader.MaxDoc;
        Statistics stats = Statistics.Collect(corpus, sample);
        int Df(string field, string term) => reader.DocFreq(new Term(field, term));

        (string Term, int Df)[] tiers = [.. QueryBench.PickTerms(reader, [0.10, 0.01, 0.001, 0.0001, 0.00001])];
        var specs = new List<QuerySpec>
        {
            new("t10", "term", [Clause.Term(Fields.Body, tiers[0].Term)]),
            new("t1", "term", [Clause.Term(Fields.Body, tiers[1].Term)]),
            new("t01", "term", [Clause.Term(Fields.Body, tiers[2].Term)]),
            new("t001", "term", [Clause.Term(Fields.Body, tiers[3].Term)]),
            new("t0001", "term", [Clause.Term(Fields.Body, tiers[4].Term)]),
        };

        // Stemmed words: an inflected surface form (its stem differs from its folded form) whose stem's df is
        // closest to the tier.
        var stemmed = stats.Words
            .Where(w => w.Count >= 20 && w.Stem != w.Folded && w.Stem.Length >= 3)
            .Select(w => (w.Surface, w.Folded, w.Stem, StemDf: Df(Fields.Stem, w.Stem), BodyDf: Df(Fields.Body, w.Folded)))
            .Where(w => w.StemDf > 0 && w.StemDf >= 1.5 * w.BodyDf)
            .ToList();
        foreach ((string name, double target) in new[] { ("s10", 0.10), ("s1", 0.01), ("s01", 0.001) })
        {
            var w = stemmed.MinBy(x => Math.Abs(Math.Log((double)x.StemDf / n / target)));
            specs.Add(new(name, "stem", [Clause.Term(Fields.Stem, w.Stem, w.Folded)]));
            if (name != "s01")
            {
                specs.Add(new("x" + name[1..], "exact-first", [Clause.Term(Fields.Stem, w.Stem, w.Folded)], ExactFirst: true));
            }
        }

        // Conjunctions.
        string[] common = [.. stats.Words.Select(w => w.Folded).Distinct().Where(t => t.Length >= 3).Take(40)];
        string second = common.First(t => t != tiers[0].Term);
        specs.Add(new("a2", "and", [Clause.Term(Fields.Body, tiers[0].Term), Clause.Term(Fields.Body, second)]));
        specs.Add(new("a2r", "and", [Clause.Term(Fields.Body, tiers[0].Term), Clause.Term(Fields.Body, tiers[2].Term)]));
        string[] midTerms = [.. stats.Words.Select(w => w.Folded).Distinct()
            .Select(t => (t, df: Df(Fields.Body, t))).Where(x => x.t.Length >= 4)
            .OrderBy(x => Math.Abs(Math.Log((double)x.df / n / 0.01))).Take(2).Select(x => x.t)];
        specs.Add(new("a4", "and", [.. new[] { tiers[0].Term, second }.Concat(midTerms).Select(t => Clause.Term(Fields.Body, t))]));
        specs.Add(new("a16w", "and", [.. common.Where(t => t.All(char.IsAsciiLetterLower)).Take(16).Select(t => Clause.Term(Fields.Body, t))]));
        specs.Add(new("a16s", "and", [.. stats.Sentence.Select(t => Clause.Term(Fields.Body, t))]));

        // Phrases.
        specs.Add(new("p2", "phrase", [Clause.Phrase(stats.Bigrams[0])]));
        string[] midBigram = stats.Bigrams.Skip(stats.Bigrams.Count / 20).First();
        specs.Add(new("p2r", "phrase", [Clause.Phrase(midBigram)]));
        specs.Add(new("p3", "phrase", [Clause.Phrase(stats.Trigram)]));

        // Misspellings of a 1 % and a 10 % word: one inner letter dropped, a term the index (almost) lacks.
        foreach ((string name, string word) in new[] { ("f1", tiers[1].Term), ("f10", tiers[0].Term) })
        {
            string typo = Enumerable.Range(1, word.Length - 2).Select(i => word.Remove(i, 1)).MinBy(t => Df(Fields.Body, t))!;
            specs.Add(new(name, "typo", [Clause.Term(Fields.Body, typo)], Typo: true));
        }

        // Later pages.
        specs.Add(new("g2", "page", [Clause.Term(Fields.Body, tiers[0].Term)], Page: 2));
        specs.Add(new("g5", "page", [Clause.Term(Fields.Body, tiers[0].Term)], Page: 5));
        specs.Add(new("g2r", "page", [Clause.Term(Fields.Body, tiers[1].Term)], Page: 2));
        specs.Add(new("gx2", "page", specs.First(s => s.Name == "x10").Clauses, ExactFirst: true, Page: 2));
        return specs;
    }

    /// <summary>Word, bigram and trigram counts of a sample of generated bodies.</summary>
    private sealed record Statistics(IReadOnlyList<Word> Words, IReadOnlyList<string[]> Bigrams, string[] Trigram, string[] Sentence)
    {
        public static Statistics Collect(Corpus corpus, int count)
        {
            using var surface = new SurfaceAnalyzer();
            using var exact = new SpikeAnalyzer();
            using var stem = new StemAnalyzer();
            var words = new Dictionary<string, int>(StringComparer.Ordinal);
            var bigrams = new Dictionary<(string, string), int>();
            var trigrams = new Dictionary<(string, string, string), int>();
            string[] sentence = [];
            for (int i = 0; i < count; i++)
            {
                string body = corpus.Body(i);
                foreach (string w in DocumentAnalysis.Tokens(surface, Fields.Body, body).Terms)
                {
                    if (w.All(char.IsLetter))
                    {
                        words[w] = words.GetValueOrDefault(w) + 1;
                    }
                }

                string[] folded = DocumentAnalysis.Tokens(exact, Fields.Body, body).Terms;
                for (int j = 0; j + 1 < folded.Length; j++)
                {
                    if (folded[j].Length >= 3 && folded[j + 1].Length >= 3 && folded[j] != folded[j + 1] && folded[j].All(char.IsAsciiLetterLower) && folded[j + 1].All(char.IsAsciiLetterLower))
                    {
                        bigrams[(folded[j], folded[j + 1])] = bigrams.GetValueOrDefault((folded[j], folded[j + 1])) + 1;
                        if (j + 2 < folded.Length && folded[j + 2].Length >= 3 && folded[j + 2] != folded[j + 1] && folded[j + 2] != folded[j] && folded[j + 2].All(char.IsAsciiLetterLower))
                        {
                            trigrams[(folded[j], folded[j + 1], folded[j + 2])] = trigrams.GetValueOrDefault((folded[j], folded[j + 1], folded[j + 2])) + 1;
                        }
                    }
                }

                string[] distinct = [.. folded.Where(t => t.All(char.IsAsciiLetterLower) && t.Length >= 3).Distinct()];
                if (sentence.Length == 0 && distinct.Length >= 16)
                {
                    sentence = distinct[..16];
                }
            }

            var list = words
                .OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(5_000)
                .Select(kv => new Word(kv.Key, kv.Value, Single(exact, kv.Key), Single(stem, kv.Key)))
                .ToList();
            return new Statistics(
                list,
                [.. bigrams.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Take(2_000).Select(kv => new[] { kv.Key.Item1, kv.Key.Item2 })],
                trigrams.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Select(kv => new[] { kv.Key.Item1, kv.Key.Item2, kv.Key.Item3 }).First(),
                sentence);
        }

        private static string Single(Analyzer analyzer, string word) =>
            DocumentAnalysis.Tokens(analyzer, Fields.Body, word).Terms is [var t, ..] ? t : word;
    }

    private sealed record Word(string Surface, int Count, string Folded, string Stem);

    /// <summary>The surface form a user types: tokenized and Turkish lower-cased, Turkish letters kept.</summary>
    private sealed class SurfaceAnalyzer : Analyzer
    {
        protected override TokenStreamComponents CreateComponents(string fieldName, TextReader reader)
        {
            var tokenizer = new StandardTokenizer(Fields.Version, reader);
            return new TokenStreamComponents(tokenizer, new TurkishLowerCaseFilter(tokenizer));
        }
    }
}
