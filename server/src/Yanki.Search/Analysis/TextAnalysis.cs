using Lucene.Net.Analysis;
using Lucene.Net.Analysis.Miscellaneous;
using Lucene.Net.Analysis.Standard;
using Lucene.Net.Analysis.TokenAttributes;
using Lucene.Net.Analysis.Tr;
using Lucene.Net.Util;
using Yanki.Search.Index;

namespace Yanki.Search.Analysis;

/// <summary>
/// The analyzer chain of the index and the query (K9; docs/m3-plan.md T10). Two forms of every word:
/// <list type="bullet">
/// <item><b>exact</b> (<see cref="IndexFields.Exact"/>): <c>StandardTokenizer</c> → <c>TurkishLowerCaseFilter</c> (I → ı,
/// İ → i) → <c>ASCIIFoldingFilter</c> (ı → i, ş → s, ğ → g, …). "Görüşme", "görüşme" and "gorusme" are one term, as are
/// "İstanbul", "ISTANBUL" and "istanbul": a Turkish speaker finds the word whether or not Turkish letters were typed,
/// on either side.</item>
/// <item><b>stem</b> (<see cref="IndexFields.Stem"/>): the exact form through <see cref="TextStemmer"/>, so
/// "toplantıda" and "toplantılar" meet "toplantı".</item>
/// </list>
/// Both fields come from one tokenizer, so their positions agree (phrases match on either). The Turkish lower-casing
/// needs the <c>tr</c> culture: <see cref="TurkishCulture.EnsureAvailable"/> runs before the first use (P18 (d)).
/// Analyzers are thread-safe and live for the process.
/// </summary>
internal static class TextAnalysis
{
    private static readonly Lazy<Analyzer> ExactAnalyzer = new(() =>
    {
        TurkishCulture.EnsureAvailable();
        return new ChainAnalyzer(stem: false);
    });

    private static readonly Lazy<Analyzer> IndexAnalyzer = new(() =>
    {
        TurkishCulture.EnsureAvailable();
        return new PerFieldAnalyzerWrapper(
            ExactAnalyzer.Value,
            new Dictionary<string, Analyzer> { [IndexFields.Stem] = new ChainAnalyzer(stem: true) });
    });

    /// <summary>The Lucene version the analyzers and the index follow.</summary>
    public const LuceneVersion Version = LuceneVersion.LUCENE_48;

    /// <summary>The analyzer an index writer uses: exact for <see cref="IndexFields.Exact"/>, stemmed for <see cref="IndexFields.Stem"/>.</summary>
    public static Analyzer Indexing => IndexAnalyzer.Value;

    /// <summary>
    /// The exact tokens of <paramref name="text"/> in order, with their UTF-16 offsets in it. A query term and a message
    /// body are read the same way; <see cref="TextStemmer.Stem"/> gives each token's stem.
    /// </summary>
    public static List<AnalyzedToken> Tokens(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var tokens = new List<AnalyzedToken>();
        if (text.Length == 0)
        {
            return tokens;
        }

        using TokenStream stream = ExactAnalyzer.Value.GetTokenStream(IndexFields.Exact, text);
        ICharTermAttribute term = stream.AddAttribute<ICharTermAttribute>();
        IOffsetAttribute offset = stream.AddAttribute<IOffsetAttribute>();
        stream.Reset();
        while (stream.IncrementToken())
        {
            tokens.Add(new AnalyzedToken(term.ToString(), offset.StartOffset, offset.EndOffset));
        }

        stream.End();
        return tokens;
    }

    private sealed class ChainAnalyzer(bool stem) : Analyzer
    {
        protected override TokenStreamComponents CreateComponents(string fieldName, TextReader reader)
        {
            var tokenizer = new StandardTokenizer(Version, reader);
            TokenStream stream = new TurkishLowerCaseFilter(tokenizer);
            stream = new ASCIIFoldingFilter(stream);
            if (stem)
            {
                stream = new StemFilter(stream);
            }

            return new TokenStreamComponents(tokenizer, stream);
        }
    }

    /// <summary>Replaces each (already exact) token with its stem; positions and offsets stay.</summary>
    private sealed class StemFilter : TokenFilter
    {
        private readonly ICharTermAttribute _term;

        public StemFilter(TokenStream input)
            : base(input)
        {
            _term = AddAttribute<ICharTermAttribute>();
        }

        public override bool IncrementToken()
        {
            if (!m_input.IncrementToken())
            {
                return false;
            }

            string exact = _term.ToString();
            string stem = TextStemmer.Stem(exact);
            if (!ReferenceEquals(stem, exact))
            {
                _term.SetEmpty().Append(stem);
            }

            return true;
        }
    }
}

/// <summary>One exact token and its [start, end) UTF-16 offsets in the analyzed text.</summary>
internal readonly record struct AnalyzedToken(string Text, int Start, int End);
