using Xunit.Abstractions;
using Yanki.Search.Analysis;

namespace Yanki.Search.Tests;

/// <summary>
/// The stemmer against <see cref="StemmerExampleList"/> (docs/m3-plan.md P20 (dt), (ej)). Recall: inflected forms whose
/// stem is their base form's stem. Collisions: words of the list one of whose stems (base or form) is also a stem of
/// another word of the list or of one of the fifty most common words. Both are computed for the stemmer before this
/// package (<see cref="LegacyTextStemmer"/>), for the product's, and for the product's rule without its protected roots
/// (what a word the lists do not know goes through); the numbers are written to the test output.
/// </summary>
public sealed class StemmerQualityTests(ITestOutputHelper output)
{
    [Fact]
    public void The_example_list_meets_its_base_forms_without_colliding()
    {
        List<Entry> entries = Parse(StemmerExampleList.Words);
        string[] common = [.. Words(StemmerExampleList.Common).Select(Fold)];
        Assert.True(entries.Count >= 300, $"the list has {entries.Count} words");

        Score before = Measure(entries, common, LegacyTextStemmer.Stem);
        Score after = Measure(entries, common, TextStemmer.Stem);
        Score fallback = Measure(entries, common, token => TextStemmer.StemWith(token, StemLexicon.Empty));
        Report("before", before);
        Report("after", after);
        Report("after, no protected roots", fallback);

        // Each remaining loss and collision is named here; a new one fails the test and has to be looked at.
        Assert.Equal(KnownLosses.Order(StringComparer.Ordinal), after.Losses.Order(StringComparer.Ordinal));
        Assert.Equal(KnownCollisions.Order(StringComparer.Ordinal), after.Collisions.Order(StringComparer.Ordinal));
        Assert.True(after.Reached >= before.Reached - 5, $"recall fell from {before.Reached} to {after.Reached}");
    }

    [Fact]
    public void Held_out_words_fare_no_worse_than_before()
    {
        List<Entry> entries = Parse(StemmerExampleList.HeldOut);
        string[] common = [.. Words(StemmerExampleList.Common).Select(Fold)];

        // Most held-out bases entered the protected roots when the lists were extended, so the product's figure measures
        // the lexicon; the rule on words it does not know is measured with the held-out bases taken out of it.
        var held = new HashSet<string>(entries.Select(e => e.Base), StringComparer.Ordinal);
        string Without(string list) => string.Join(' ', Words(list).Where(w => !held.Contains(StemLexicon.Fold(w))));
        StemLexicon unseen = StemLexicon.Build(
            Without(TurkishRoots.Nominal),
            Without(TurkishRoots.Verbal),
            StemLexicon.Alternations.Where(a => !held.Contains(StemLexicon.Fold(a.Root))));
        int protectedBases = held.Count(b => StemLexicon.Default.Roots.ContainsKey(b));
        output.WriteLine($"held out: {protectedBases} of {held.Count} bases are protected roots of the product");

        Score before = Measure(entries, common, LegacyTextStemmer.Stem);
        Score after = Measure(entries, common, TextStemmer.Stem);
        Score rule = Measure(entries, common, token => TextStemmer.StemWith(token, unseen));
        Report("held out, before", before);
        Report("held out, after", after);
        Report("held out, after, their bases not protected", rule);

        Assert.True(after.Reached >= before.Reached, $"recall fell from {before.Reached} to {after.Reached}");
        Assert.True(after.Collisions.Count <= before.Collisions.Count, $"collisions rose from {before.Collisions.Count} to {after.Collisions.Count}");
    }

    [Fact]
    public void Every_protected_root_is_one_token_of_the_chain_in_its_folded_form()
    {
        foreach (string word in Words(TurkishRoots.Nominal).Concat(Words(TurkishRoots.Verbal)))
        {
            List<AnalyzedToken> tokens = TextAnalysis.Tokens(word);
            Assert.True(tokens.Count == 1, $"'{word}' is {tokens.Count} tokens");
            Assert.Equal(tokens[0].Text, StemLexicon.Fold(word));
        }
    }

    // Forms that still do not reach their base form's stem, each a real ambiguity or a suffix the rule leaves alone.
    private static readonly string[] KnownLosses = ["resmin->resmi/resim"];

    // Words whose stems still meet an unrelated word's, as "word~other".
    private static readonly string[] KnownCollisions = [];

    private void Report(string label, Score score)
    {
        output.WriteLine(
            $"{label}: recall {score.Reached}/{score.Forms} forms; collisions {score.Collisions.Count} of {score.Words} words");
        output.WriteLine($"  losses: {string.Join(", ", score.Losses)}");
        output.WriteLine($"  collisions: {string.Join(", ", score.Collisions)}");
    }

    private static Score Measure(List<Entry> entries, string[] common, Func<string, string> stem)
    {
        int forms = 0;
        int reached = 0;
        var losses = new List<string>();
        var owners = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void Own(string stemmed, string owner)
        {
            if (!owners.TryGetValue(stemmed, out HashSet<string>? set))
            {
                owners[stemmed] = set = new HashSet<string>(StringComparer.Ordinal);
            }

            set.Add(owner);
        }

        var stemsOf = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (Entry entry in entries)
        {
            string baseStem = stem(entry.Base);
            var stems = new HashSet<string>(StringComparer.Ordinal) { baseStem };
            foreach (string form in entry.Forms)
            {
                forms++;
                string formStem = stem(form);
                stems.Add(formStem);
                if (formStem == baseStem)
                {
                    reached++;
                }
                else
                {
                    losses.Add($"{form}->{formStem}/{baseStem}");
                }
            }

            stemsOf[entry.Base] = stems;
            foreach (string s in stems)
            {
                Own(s, entry.Base);
            }
        }

        foreach (string word in common)
        {
            Own(stem(word), word);
        }

        var collisions = new List<string>();
        foreach (Entry entry in entries)
        {
            var others = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string s in stemsOf[entry.Base])
            {
                others.UnionWith(owners[s].Where(o => o != entry.Base));
            }

            if (others.Count > 0)
            {
                collisions.Add($"{entry.Base}~{string.Join("|", others)}");
            }
        }

        return new Score(entries.Count, forms, reached, losses, collisions);
    }

    private static List<Entry> Parse(string list)
    {
        var entries = new List<Entry>();
        foreach (string raw in list.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            int colon = line.IndexOf(':', StringComparison.Ordinal);
            entries.Add(new Entry(Fold(line[..colon]), [.. Words(line[(colon + 1)..]).Select(Fold)]));
        }

        return entries;
    }

    private static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    // The exact form the chain gives the stemmer.
    private static string Fold(string word) => Assert.Single(TextAnalysis.Tokens(word)).Text;

    private sealed record Entry(string Base, string[] Forms);

    private sealed record Score(int Words, int Forms, int Reached, List<string> Losses, List<string> Collisions);
}
