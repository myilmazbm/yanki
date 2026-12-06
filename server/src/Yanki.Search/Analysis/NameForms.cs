using System.Buffers;

namespace Yanki.Search.Analysis;

/// <summary>
/// M4 (m4-search-files, index format 5): the forms of an attachment's name that the index holds, so that the strings a
/// person types or pastes are found although a query is never cut. The same analysis runs on both sides: a query word
/// stays one token as long as the word-break rules keep its joiners inside it, and a single-token query matches only a
/// token of the index, so the index holds the name analyzed in the shapes a person can type.
/// </summary>
/// <remarks>
/// A name's <b>parts</b> are what <see cref="TextAnalysis.NameWords"/> leaves between the characters it turns into
/// spaces. A <b>form</b> is a substring of the name that starts at the start of a part and ends at the end of a part.
/// The forms, each one more value of the exact and the stemmed field (<see cref="TextAnalysis.ValueGap"/> positions
/// apart, so no phrase runs from one into the next), in this order:
/// <list type="number">
/// <item>the cut words (<see cref="TextAnalysis.NameWords"/>), always; then the whole name uncut;</item>
/// <item>the name without its last extension (the last part, when a <c>.</c> stands right before it), uncut;</item>
/// <item>inside each run of parts that only <see cref="JoinerCharacters">joiners</see> separate, from the left: every
/// form of two or more parts when the run has at most <see cref="AllFormsRunParts"/> parts, else only those that start
/// at the run's beginning or end at its end; by start, then by length.</item>
/// </list>
/// A form that adds nothing is not written: the same string as one already written, or a form whose tokens (text and
/// place) are the cut words' tokens over the same units (the cut value already holds them adjacent; this also drops the
/// whole name when cutting it changes no token). Beyond the values of item 1 at most <see cref="MaxExtraForms"/> forms
/// are written, in the order above. Every token carries its offsets in the name, so highlights need no search.
/// <para>
/// Cost. The chain runs at most <see cref="MaxAnalyses"/> times per name, on the index and on the highlight path alike
/// (the cut words, the whole name and the forms tried); a form not tried by then is not written. A form the tokenizer
/// surely cuts as the cut words is not tried: its first part starts with a plain character (a Latin letter or a digit,
/// U+0000 to U+024F), and each gap between its parts stands between two plain characters with no token of the whole
/// name covering a character of it. Between plain characters the word-break rules break on both sides of such a gap
/// wherever the form starts, as in the cut words; elsewhere (marks, format characters, Hebrew, kana, ideographs) the
/// tokenizer's longest match makes a gap depend on where the token began, so those forms are tried. A value holds at
/// most one token per unit of the name, so a name of 100 units costs at most 18 x 100 tokens in the index.
/// </para>
/// </remarks>
internal static class NameForms
{
    /// <summary>At most this many forms beyond the cut words and the whole name.</summary>
    public const int MaxExtraForms = 16;

    /// <summary>A run of at most this many parts gives every form of two or more parts; a longer one its ends only.</summary>
    public const int AllFormsRunParts = 6;

    /// <summary>The chain runs at most this many times per name: the cut words, the whole name and the forms tried.</summary>
    public const int MaxAnalyses = 2 + (2 * MaxExtraForms);

    /// <summary>
    /// The characters the chain's tokenizer (<c>StandardTokenizer</c>, the word-break rules of UAX #29) keeps
    /// inside a word between two parts and that <see cref="TextAnalysis.NameWords"/> turns into spaces: <c>_</c> and the
    /// other connector punctuation (ExtendNumLet: U+005F, U+203F, U+2040, U+2054, U+FE33, U+FE34, U+FE4D-U+FE4F, U+FF3F);
    /// <c>.</c>, the apostrophe and the typographic apostrophes (MidNumLet and Single_Quote: U+0027, U+002E, U+2018,
    /// U+2019, U+2024, U+FE52, U+FF07, U+FF0E); <c>:</c> and its kin between letters (MidLetter: U+003A, U+00B7, U+02D7,
    /// U+0387, U+05F4, U+2027, U+FE13, U+FE55, U+FF1A); <c>,</c> <c>;</c> and their kin between digits (MidNum: U+002C,
    /// U+003B, U+037E, U+0589, U+060C, U+060D, U+066C, U+07F8, U+2044, U+FE10, U+FE14, U+FE50, U+FE54, U+FF0C, U+FF1B);
    /// <c>"</c> between Hebrew letters (U+0022); and the few punctuation and modifier characters the rules count as
    /// letters, digits or katakana (U+05F3, U+066B, U+309B, U+309C, U+30A0). <c>FileSearchTests</c> holds this list to
    /// the tokenizer over the whole basic plane.
    /// </summary>
    public const string JoinerCharacters =
        "\"',.:;_·˗;·։׳״،؍٫٬߸‘’․‧‿⁀"
        + "⁄⁔゛゜゠︐︓︔︳︴﹍﹎﹏﹐﹒﹔﹕＇，"
        + "．：；＿";

    private static readonly SearchValues<char> Joiners = SearchValues.Create(JoinerCharacters);

    /// <summary>
    /// The forms of <paramref name="name"/> to index, in order: the cut words first (always), then the whole name uncut
    /// unless it adds nothing, then at most <see cref="MaxExtraForms"/> more. Pure; every token's offsets are in the name.
    /// </summary>
    public static List<NameForm> Of(string name) => Of(name, out _);

    /// <summary>As <see cref="Of(string)"/>; <paramref name="analyses"/> is how many times the chain ran.</summary>
    internal static List<NameForm> Of(string name, out int analyses)
    {
        ArgumentNullException.ThrowIfNull(name);
        string cut = TextAnalysis.NameWords(name);
        List<AnalyzedToken> cutTokens = TextAnalysis.Tokens(cut);
        var forms = new List<NameForm> { new(cut, 0, cutTokens) };
        analyses = 1;
        if (name.Length == 0)
        {
            return forms;
        }

        var builder = new Builder(name, cutTokens, forms);
        List<AnalyzedToken> wholeTokens = TextAnalysis.Tokens(name);
        builder.Add(0, name.Length, extra: false, wholeTokens);
        List<(int Start, int End)> parts = Parts(cut);
        if (parts.Count < 2)
        {
            analyses = builder.Analyses;
            return forms;
        }

        // Whether the form of parts first to last may differ from the cut words (else it is not tried).
        int[] openBefore = OpenGaps(name, parts, wholeTokens);
        bool MayAdd(int first, int last) => openBefore[last] > openBefore[first] || !IsPlain(name[parts[first].Start]);

        // 2: the name without its last extension.
        if (name[parts[^1].Start - 1] == '.' && MayAdd(0, parts.Count - 2))
        {
            builder.Add(parts[0].Start, parts[^2].End, extra: true);
        }

        // 3: the runs of parts that only joiners separate, from the left.
        int first = 0;
        for (int i = 1; i <= parts.Count && !builder.Full; i++)
        {
            if (i < parts.Count && !name.AsSpan(parts[i - 1].End, parts[i].Start - parts[i - 1].End).ContainsAnyExcept(Joiners))
            {
                continue; // Only joiners between this part and the last: the run goes on.
            }

            int count = i - first;
            for (int s = 0; s < count - 1 && !builder.Full; s++)
            {
                for (int e = s + 1; e < count && !builder.Full; e++)
                {
                    if ((count <= AllFormsRunParts || s == 0 || e == count - 1) && MayAdd(first + s, first + e))
                    {
                        builder.Add(parts[first + s].Start, parts[first + e].End, extra: true);
                    }
                }
            }

            first = i;
        }

        analyses = builder.Analyses;
        return forms;
    }

    /// <summary>
    /// For each part i, how many of the gaps before it (gap k lies between part k and part k + 1) are open: a token of
    /// the whole name covers a character of the gap, or a character beside it is not plain. Parts first to last hold an
    /// open gap when the count at last exceeds the count at first.
    /// </summary>
    private static int[] OpenGaps(string name, List<(int Start, int End)> parts, List<AnalyzedToken> wholeTokens)
    {
        var open = new bool[parts.Count - 1];
        for (int g = 0; g < open.Length; g++)
        {
            open[g] = !IsPlain(name[parts[g].End - 1]) || !IsPlain(name[parts[g + 1].Start]);
        }

        int k = 0;
        foreach (AnalyzedToken token in wholeTokens)
        {
            while (k < open.Length && parts[k + 1].Start <= token.Start)
            {
                k++; // Gap k ends at or before this token: no later token reaches it.
            }

            for (int g = k; g < open.Length && parts[g].End < token.End; g++)
            {
                open[g] = true;
            }
        }

        var before = new int[parts.Count];
        for (int i = 1; i < parts.Count; i++)
        {
            before[i] = before[i - 1] + (open[i - 1] ? 1 : 0);
        }

        return before;
    }

    /// <summary>A Latin letter or a digit (U+0000 to U+024F): the word-break rules treat it the same in any context.</summary>
    private static bool IsPlain(char c) => c < 'ɐ' && char.IsLetterOrDigit(c);

    /// <summary>Whether <paramref name="c"/> is one of <see cref="JoinerCharacters"/>.</summary>
    public static bool IsJoiner(char c) => Joiners.Contains(c);

    /// <summary>The [start, end) ranges of the non-space runs of a cut name.</summary>
    private static List<(int Start, int End)> Parts(string cut)
    {
        var parts = new List<(int Start, int End)>();
        int start = -1;
        for (int i = 0; i <= cut.Length; i++)
        {
            bool inPart = i < cut.Length && cut[i] != ' ';
            if (inPart && start < 0)
            {
                start = i;
            }
            else if (!inPart && start >= 0)
            {
                parts.Add((start, i));
                start = -1;
            }
        }

        return parts;
    }

    private sealed class Builder(string name, List<AnalyzedToken> cutTokens, List<NameForm> forms)
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private int _extra;

        public bool Full => _extra >= MaxExtraForms || Analyses >= MaxAnalyses;

        /// <summary>How many times the chain ran for this name, the cut words included.</summary>
        public int Analyses { get; private set; } = 1;

        public void Add(int start, int end, bool extra, List<AnalyzedToken>? analyzed = null)
        {
            if (extra && Full)
            {
                return;
            }

            string text = start == 0 && end == name.Length ? name : name[start..end];
            if (!_seen.Add(text))
            {
                return; // The same string as one already written (or already found to add nothing).
            }

            List<AnalyzedToken> tokens = analyzed ?? TextAnalysis.Tokens(text);
            Analyses++;
            if (start != 0)
            {
                for (int i = 0; i < tokens.Count; i++)
                {
                    AnalyzedToken token = tokens[i];
                    tokens[i] = new AnalyzedToken(token.Text, token.Start + start, token.End + start);
                }
            }

            if (SameAsCut(tokens, start, end))
            {
                return;
            }

            forms.Add(new NameForm(text, start, tokens));
            if (extra)
            {
                _extra++;
            }
        }

        /// <summary>Whether <paramref name="tokens"/> are the cut words' tokens inside [start, end), text and place.</summary>
        private bool SameAsCut(List<AnalyzedToken> tokens, int start, int end)
        {
            int j = 0;
            while (j < cutTokens.Count && cutTokens[j].Start < start)
            {
                j++;
            }

            foreach (AnalyzedToken token in tokens)
            {
                if (j >= cutTokens.Count || cutTokens[j] != token)
                {
                    return false;
                }

                j++;
            }

            return j >= cutTokens.Count || cutTokens[j].Start >= end;
        }
    }
}

/// <summary>One indexed form of a name: its text, where it starts in the name, and its exact tokens with offsets in the name.</summary>
internal sealed record NameForm(string Text, int Start, List<AnalyzedToken> Tokens);
