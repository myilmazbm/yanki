using System.Globalization;
using System.Text;
using System.Text.Json;

using Lucene.Net.Index;
using Lucene.Net.Store;

using Yanki.Seed;

namespace Yanki.SearchBench;

/// <summary>
/// <c>product-mix</c> (m3-measure, docs/m3-plan.md section 6): the query mix of the product's search measurement,
/// written before any run. It reads document frequencies from the product's own index (the folded field <c>x</c>
/// of a generation directory) and words from generated bodies (the same <see cref="RealisticText"/> the index holds),
/// and writes the query texts as a user types them: single words by document-frequency tier, an inflected word
/// (stemming), conjunctions, phrases, misspellings, filtered queries and later pages, each with a weight.
/// </summary>
internal static class ProductMix
{
    private const string Exact = "x";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static int Run(string index, string output, ulong seed, int sample)
    {
        using FSDirectory directory = FSDirectory.Open(index);
        using DirectoryReader reader = DirectoryReader.Open(directory);
        long n = reader.NumDocs;
        int Df(string term) => reader.DocFreq(new Term(Exact, term));

        // Single words by tier, from the index's own terms.
        double[] targets = [0.10, 0.01, 0.001, 0.0001, 0.00001];
        var best = new (string Term, int Df, double Distance)[targets.Length];
        for (int i = 0; i < best.Length; i++)
        {
            best[i] = (string.Empty, 0, double.MaxValue);
        }

        TermsEnum terms = MultiFields.GetTerms(reader, Exact).GetEnumerator();
        while (terms.MoveNext())
        {
            string text = terms.Term.Utf8ToString();
            if (text.Length < 4 || !text.All(char.IsAsciiLetterLower))
            {
                continue;
            }

            int df = terms.DocFreq;
            for (int i = 0; i < targets.Length; i++)
            {
                double distance = Math.Abs(Math.Log((double)df / n / targets[i]));
                if (distance < best[i].Distance)
                {
                    best[i] = (text, df, distance);
                }
            }
        }

        // Words and pairs as typed, from generated bodies.
        var text2 = new RealisticText();
        var surfaces = new Dictionary<string, int>(StringComparer.Ordinal);
        var bigrams = new Dictionary<(string, string), int>();
        var trigrams = new Dictionary<(string, string, string), int>();
        var tr = CultureInfo.GetCultureInfo("tr-TR");
        for (int i = 0; i < sample; i++)
        {
            SplitMix rng = SplitMix.For(seed, 23, i);
            string[] words = [.. Words(text2.Body(ref rng), tr)];
            for (int j = 0; j < words.Length; j++)
            {
                surfaces[words[j]] = surfaces.GetValueOrDefault(words[j]) + 1;
                if (j + 1 < words.Length && words[j].Length >= 3 && words[j + 1].Length >= 3 && words[j] != words[j + 1])
                {
                    bigrams[(words[j], words[j + 1])] = bigrams.GetValueOrDefault((words[j], words[j + 1])) + 1;
                    if (j + 2 < words.Length && words[j + 2].Length >= 3)
                    {
                        trigrams[(words[j], words[j + 1], words[j + 2])] = trigrams.GetValueOrDefault((words[j], words[j + 1], words[j + 2])) + 1;
                    }
                }
            }
        }

        // An inflected word: a surface form with a Turkish suffix whose own folded form is rarer in the index than its
        // stem's family would be (its document frequency 0.05-0.5 %), the most frequent such form.
        string[] suffixes = ["larda", "lerde", "ları", "leri", "lara", "lere", "ında", "inde", "ından", "inden", "lar", "ler", "da", "de"];
        string inflected = surfaces
            .Where(kv => kv.Key.Length >= 7 && suffixes.Any(s => kv.Key.EndsWith(s, StringComparison.Ordinal)) && kv.Key.Any(c => "çğıöşü".Contains(c, StringComparison.Ordinal)))
            .Select(kv => (Word: kv.Key, Count: kv.Value, Df: Df(Fold(kv.Key))))
            .Where(w => w.Df > n * 0.0005 && w.Df < n * 0.005)
            .OrderByDescending(w => w.Count)
            .Select(w => w.Word)
            .First();
        string[] common = [.. surfaces.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).Where(w => w.Length >= 3 && w.All(char.IsLetter)).Take(60)];
        (string, string) phrase2 = bigrams.Where(kv => kv.Key.Item1.All(char.IsLetter) && kv.Key.Item2.All(char.IsLetter)).OrderByDescending(kv => kv.Value).Skip(10).First().Key;
        (string, string, string) phrase3 = trigrams.Where(kv => kv.Key.Item1.All(char.IsLetter) && kv.Key.Item2.All(char.IsLetter) && kv.Key.Item3.All(char.IsLetter)).OrderByDescending(kv => kv.Value).First().Key;
        string mid = best[1].Term;
        string top = best[0].Term;
        string Typo(string word) => Enumerable.Range(1, word.Length - 2).Select(i => word.Remove(i, 1)).OrderBy(t => Df(t)).ThenBy(t => t, StringComparer.Ordinal).First();

        var mix = new List<Dictionary<string, object>>
        {
            Entry("t10", "term", top, 1.5),
            Entry("t1", "term", mid, 1.5),
            Entry("t01", "term", best[2].Term, 1),
            Entry("t001", "term", best[3].Term, 1),
            Entry("t0001", "term", best[4].Term, 1),
            Entry("s1", "stem", inflected, 1),
            Entry("a2", "and", $"{top} {mid}", 1),
            Entry("a4", "and", string.Join(' ', common.Where(w => w != top && w != mid).Take(2).Prepend(mid).Prepend(top)), 0.5),
            Entry("a16", "and", string.Join(' ', common.Take(16)), 0.25),
            Entry("p2", "phrase", $"\"{phrase2.Item1} {phrase2.Item2}\"", 0.75),
            Entry("p3", "phrase", $"\"{phrase3.Item1} {phrase3.Item2} {phrase3.Item3}\"", 0.5),
            Entry("f1", "typo", Typo(mid), 0.75),
            Entry("f10", "typo", Typo(top), 0.5),
            Entry("t1in", "filter-in", mid, 1, "in"),
            Entry("t10from", "filter-from", top, 1, "from"),
            Entry("t1recent", "filter-time", mid, 0.75, "recent"),
            Entry("g2", "page", top, 0.5, pages: 2),
            Entry("g5", "page", top, 0.25, pages: 5),
        };

        var tiers = best.Select((b, i) => new { target = targets[i], term = b.Term, df = b.Df, share = (double)b.Df / n }).ToList();
        string json = JsonSerializer.Serialize(mix, Indented);
        File.WriteAllText(output, json, new UTF8Encoding(false));
        Console.WriteLine(json);
        Console.WriteLine(JsonSerializer.Serialize(new { documents = n, tiers, inflected, inflectedFoldedDf = Df(Fold(inflected)) }, Compact));
        return 0;
    }

    private static Dictionary<string, object> Entry(string name, string kind, string q, double weight, string filter = "none", int pages = 1) =>
        new Dictionary<string, object> { ["name"] = name, ["kind"] = kind, ["q"] = q, ["filter"] = filter, ["pages"] = pages, ["weight"] = weight };

    private static IEnumerable<string> Words(string body, CultureInfo tr)
    {
        var word = new StringBuilder();
        foreach (char c in body + " ")
        {
            if (char.IsLetter(c))
            {
                word.Append(char.ToLower(c, tr));
            }
            else if (word.Length > 0)
            {
                yield return word.ToString();
                word.Clear();
            }
        }
    }

    /// <summary>The folding the index's <c>x</c> field applies to Turkish letters (approximation for picking words).</summary>
    private static string Fold(string word)
    {
        var builder = new StringBuilder(word.Length);
        foreach (char c in word)
        {
            builder.Append(c switch
            {
                'ç' => 'c',
                'ğ' => 'g',
                'ı' => 'i',
                'ö' => 'o',
                'ş' => 's',
                'ü' => 'u',
                'â' => 'a',
                'î' => 'i',
                'û' => 'u',
                _ => c,
            });
        }

        return builder.ToString();
    }
}
