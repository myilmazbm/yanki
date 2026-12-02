using System.Security.Cryptography;
using System.Text;
using Lucene.Net.Analysis;
using Lucene.Net.Analysis.TokenAttributes;
using Yanki.Search.Analysis;
using Yanki.Search.Index;

namespace Yanki.Search.Tests;

/// <summary>
/// The terms an index holds come from the analysis chain, so a change of the stem rule or of its lists makes every index
/// built before it disagree with the queries (docs/m3-plan.md P20 (er)): such an index must be rebuilt, which the node
/// does when the index format differs. This test fingerprints the chain's output (both indexed fields) over the stemmer's
/// example lists and the protected roots, and holds the pair (fingerprint, index format) to the one recorded here.
/// </summary>
public sealed class IndexFormatGuardTests
{
    /// <summary>The fingerprint the chain gave when <see cref="RecordedFormat"/> was set.</summary>
    private const string RecordedFingerprint = "e61b3e4af1fb14ff02f99d13d486bf3a73cf08be235a795814200eb338107e30";

    /// <summary>The index format the fingerprint was recorded with (<see cref="LuceneSearchIndexHandle.Format"/>).</summary>
    private const string RecordedFormat = "4";

    [Fact]
    public void A_changed_stem_output_comes_with_a_new_index_format()
    {
        string fingerprint = Fingerprint();
        string format = LuceneSearchIndexHandle.Format;
        if (fingerprint != RecordedFingerprint && format == RecordedFormat)
        {
            Assert.Fail(
                $"The analysis chain's output over the example lists and the protected roots changed (fingerprint {fingerprint}, " +
                $"recorded {RecordedFingerprint}) while the index format is still {format}. Indexes built before hold other terms: " +
                "raise LuceneSearchIndexHandle.Format (an index of another format is refused and rebuilt), then record the new pair here.");
        }

        Assert.True(
            fingerprint == RecordedFingerprint && format == RecordedFormat,
            $"The index format changed to {format}: record the pair here (fingerprint {fingerprint}, format {format}).");
    }

    /// <summary>
    /// SHA-256 over every distinct word of the lists (ordinal order, so moving a word changes nothing), each with the
    /// terms both indexed fields give it.
    /// </summary>
    private static string Fingerprint()
    {
        var words = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string list in new[] { StemmerExampleList.Words, StemmerExampleList.HeldOut, StemmerExampleList.Common })
        {
            foreach (string raw in list.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length > 0 && !line.StartsWith('#'))
                {
                    words.UnionWith(Split(line.Replace(':', ' ')));
                }
            }
        }

        words.UnionWith(Split(TurkishRoots.Nominal));
        words.UnionWith(Split(TurkishRoots.Verbal));
        foreach ((string stem, string root) in StemLexicon.Alternations)
        {
            words.Add(stem);
            words.Add(root);
        }

        var text = new StringBuilder();
        foreach (string word in words)
        {
            text.Append(word).Append('\t')
                .AppendJoin(' ', Terms(IndexFields.Exact, word)).Append('\t')
                .AppendJoin(' ', Terms(IndexFields.Stem, word)).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static string[] Split(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static List<string> Terms(string field, string text)
    {
        var terms = new List<string>();
        using TokenStream stream = TextAnalysis.Indexing.GetTokenStream(field, text);
        ICharTermAttribute term = stream.AddAttribute<ICharTermAttribute>();
        stream.Reset();
        while (stream.IncrementToken())
        {
            terms.Add(term.ToString());
        }

        stream.End();
        return terms;
    }
}
