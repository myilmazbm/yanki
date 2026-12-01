using System.Numerics;

namespace Yanki.Search.Analysis;

/// <summary>
/// The stem of one folded token (K9: "toplantıda" finds "toplantı"; docs/m3-plan.md T10, P20 (ej)). It runs after
/// Turkish lower-casing and ASCII folding, so it sees <c>toplantida</c>, never <c>toplantıda</c>: a harmony-blind suffix
/// stripper is what works on text typed without Turkish letters. The same function stems the indexed text and the
/// query, so a match never depends on the stem being a real word; what it decides is which forms share a stem (recall)
/// and which do not (precision).
/// </summary>
/// <remarks>
/// <para>Cut at the first apostrophe (<c>ahmet'e</c> → <c>ahmet</c>); a token with a digit or a letter outside
/// <c>a</c>–<c>z</c> stops there. Then one step at a time, each a function of the current form alone (so a word and its
/// inflected forms, once they meet, go on together; no step is counted):</para>
/// <list type="number">
/// <item>A protected root (<see cref="StemLexicon"/>: a few thousand base forms, also the stem a vowel drop or a doubled
/// consonant leaves, and a root whose last consonant softened) is not stripped: <c>vardiya</c>, <c>kredi</c>,
/// <c>bildirim</c> stay whole.</item>
/// <item>Otherwise every known suffix the form ends with is a candidate, each allowed only down to the roots of its
/// kind: a nominal suffix to a known noun or to any stem of three letters or more that keeps the longest protected root
/// the form starts with (<c>siparisi</c> → <c>siparis</c>, never <c>sipari</c>); the possessive after a vowel to a known
/// noun; the past to a known noun or verb; the copula after a vowel (<c>-ydı</c>) to a known noun ending in a vowel, or
/// like a nominal suffix to an unknown stem; any other verbal suffix (and the progressive, also with a narrowed vowel:
/// <c>bekliyor</c> → <c>bekle</c>) to a known verb root only; the English plural like a nominal suffix.</item>
/// <item>If candidates reach protected roots, one written as such beats one that needs a softened consonant
/// (<c>suda</c> → <c>su</c>), a nominal reading beats a verbal one (<c>hesaplar</c> → <c>hesap</c>), the copula after a
/// vowel counts no more than a verbal reading (<c>yaydı</c> → <c>yay</c>, not <c>ya</c>), and the longer root
/// wins (<c>adama</c> → <c>adam</c>), except that a verb's negative is not its verbal noun with a copula
/// (<c>beklemedim</c> → <c>bekle</c>, not <c>bekleme</c>); else the candidate that strips the longest Turkish suffix, else the English
/// plural; else the steps end.</item>
/// </list>
/// <para>Last, the stem of a vowel drop or a doubled consonant becomes its root (<c>izn</c> → <c>izin</c>), and a final
/// <c>b</c>/<c>d</c>/<c>g</c> that is not part of a protected root becomes <c>p</c>/<c>t</c>/<c>k</c> (<c>kitab</c> →
/// <c>kitap</c>). Pure; thread-safe; allocates only the returned stem.</para>
/// </remarks>
internal static class TextStemmer
{
    /// <summary>Fewest letters a strip may leave when what is left is not a protected root.</summary>
    internal const int MinStem = 3;

    // Prefix lengths up to this many letters are looked up in the lexicon (a ulong bit per length); longer prefixes are
    // never protected roots.
    private const int MaxLookupLength = 63;

    /// <summary>The stem of <paramref name="folded"/>, a token after lower-casing and folding.</summary>
    public static string Stem(string folded) => StemWith(folded, StemLexicon.Default);

    /// <summary>The stem of <paramref name="folded"/> under <paramref name="lexicon"/>.</summary>
    internal static string StemWith(string folded, StemLexicon lexicon)
    {
        ArgumentNullException.ThrowIfNull(folded);
        ArgumentNullException.ThrowIfNull(lexicon);
        ReadOnlySpan<char> token = folded.AsSpan();
        int apostrophe = token.IndexOf('\'');
        if (apostrophe > 0)
        {
            token = token[..apostrophe];
        }

        if (!IsPlainWord(token))
        {
            return token.Length == folded.Length ? folded : token.ToString();
        }

        // The current form lives in buffer[..length]. A step only shortens it, except that the English "ies" → "y" and
        // a restored narrowed vowel rewrite its last letter; the prefix masks are recomputed then.
        Span<char> buffer = token.Length <= 64 ? stackalloc char[token.Length] : new char[token.Length];
        token.CopyTo(buffer);
        int length = token.Length;
        bool rewritten = false;
        Prefixes prefixes = Prefixes.Of(lexicon, buffer[..length]);
        while (!prefixes.IsRoot(length))
        {
            Step step = Choose(lexicon, buffer[..length], prefixes);
            if (step.Length < 0)
            {
                break;
            }

            length = step.Length;
            if (step.Last != '\0')
            {
                buffer[length - 1] = step.Last;
                rewritten = true;
                prefixes = Prefixes.Of(lexicon, buffer[..length]);
            }
        }

        ReadOnlySpan<char> stem = buffer[..length];
        string? canonical = lexicon.Canonical(stem);
        if (canonical is not null)
        {
            return canonical;
        }

        char hard = StemLexicon.Harden(stem[^1]);
        if (stem.Length >= 2 && !prefixes.IsRoot(length) && hard != stem[^1])
        {
            return string.Concat(stem[..^1], new ReadOnlySpan<char>(in hard));
        }

        return !rewritten && length == folded.Length ? folded : stem.ToString();
    }

    private static Step Choose(StemLexicon lexicon, ReadOnlySpan<char> form, Prefixes prefixes)
    {
        int length = form.Length;
        int floor = prefixes.Floor(lexicon, form);
        Step known = Step.None;
        int knownRank = -1;
        Reading knownReading = Reading.Nominal;
        int unknownTurkish = -1;

        // Bit n: a verbal suffix reaches a verb root as written at n letters (read when a copula reading wins below).
        ulong verbalAsWritten = 0;

        // A strip to a protected root, best first: a noun as written ("hesaplar" → hesap, not hesapla); a noun whose
        // k or p softened, which is regular ("alacağı" → alacak, not al); a noun before a copula or person ending,
        // rarer than a case or possessive ("işimiz" → iş, not isim + iz); a verb as written, or a noun before the copula
        // after a vowel, the rarest reading of all ("yaydı" → yay, not ya + ydı); a noun whose t softened, which most
        // nouns in t do not ("taşıdı" → taşı, not taşıt); a verb whose t softened ("gidiyor"). Among equals the longer
        // root wins ("adama" → adam, not ada).
        void Known(int stemLength, Softening softening, Reading reading, char last = '\0')
        {
            int rank = (reading, softening) switch
            {
                (Reading.Nominal, Softening.None) => 6,
                (Reading.Nominal, Softening.Regular) => 5,
                (Reading.Copula, Softening.None) => 4,
                (Reading.Verbal or Reading.CopulaAfterVowel, Softening.None) => 3,
                (Reading.Nominal or Reading.Copula or Reading.CopulaAfterVowel, _) => 2,
                _ => 1,
            };
            if (reading == Reading.Verbal && rank == 3 && last == '\0' && stemLength <= MaxLookupLength)
            {
                verbalAsWritten |= 1UL << stemLength;
            }

            if (rank > knownRank || (rank == knownRank && stemLength > known.Length))
            {
                known = new Step(stemLength, last);
                knownRank = rank;
                knownReading = reading;
            }
        }

        int longest = Math.Min(lexicon.MaxSuffixLength, length - 2);
        Span<char> scratch = length <= 64 ? stackalloc char[length] : new char[length];
        for (int k = 1; k <= longest; k++)
        {
            SuffixKind kind = lexicon.Suffix(form[^k..]);
            if (kind == SuffixKind.None)
            {
                continue;
            }

            int r = length - k;
            bool isNominal = prefixes.IsNominal(r);
            bool isVerbal = prefixes.IsVerbal(r);
            Softening softening = !prefixes.IsSoftened(r) ? Softening.None : form[r - 1] == 'd' ? Softening.OfT : Softening.Regular;
            if ((kind & SuffixKind.Nominal) != 0)
            {
                if (isNominal)
                {
                    Known(r, softening, Reading.Nominal);
                }
                else if (r >= MinStem && r >= floor)
                {
                    unknownTurkish = r;
                }
            }

            if ((kind & SuffixKind.NominalAfterVowel) != 0 && isNominal && IsVowel(form[r - 1]))
            {
                Known(r, softening, Reading.Nominal);
            }

            if ((kind & (SuffixKind.Past | SuffixKind.Copula)) != 0 && isNominal)
            {
                Known(r, softening, Reading.Copula);
            }

            if ((kind & SuffixKind.CopulaAfterVowel) != 0)
            {
                if (isNominal && IsVowel(form[r - 1]))
                {
                    Known(r, softening, Reading.CopulaAfterVowel);
                }
                else if (!isNominal && r >= MinStem && r >= floor)
                {
                    unknownTurkish = r;
                }
            }

            if ((kind & (SuffixKind.Past | SuffixKind.Verbal | SuffixKind.Progressive)) != 0 && isVerbal)
            {
                Known(r, softening, Reading.Verbal);
            }

            if ((kind & SuffixKind.Progressive) != 0 && !isVerbal)
            {
                // "bekliyor" → bekl + e; "anlıyor" → anl + a. The restored vowel replaces the suffix's first letter.
                form[..r].CopyTo(scratch);
                foreach (char vowel in (ReadOnlySpan<char>)['e', 'a'])
                {
                    scratch[r] = vowel;
                    RootKind restored = lexicon.Kind(scratch[..(r + 1)]);
                    if ((restored & RootKind.Verbal) != 0)
                    {
                        Known(r + 1, (restored & RootKind.Softened) == 0 ? Softening.None : Softening.OfT, Reading.Verbal, vowel);
                        break;
                    }
                }
            }
        }

        // The English plural ("meetings" → meeting, "priorities" → priority), held to the nominal rule.
        if (length >= 5 && form.EndsWith("ies", StringComparison.Ordinal))
        {
            Span<char> singular = scratch[..(length - 2)];
            form[..^3].CopyTo(singular);
            singular[^1] = 'y';
            RootKind kind = lexicon.Kind(singular);
            if ((kind & RootKind.Nominal) != 0)
            {
                Known(length - 2, Softening.None, Reading.Nominal, 'y');
            }
            else if (knownRank < 0 && unknownTurkish < 0 && length - 2 >= floor)
            {
                return new Step(length - 2, 'y');
            }
        }
        else if (length >= 4 && form[^1] == 's' && form[^2] is not ('s' or 'u' or 'i'))
        {
            if (prefixes.IsNominal(length - 1))
            {
                Known(length - 1, prefixes.IsSoftened(length - 1) ? Softening.Regular : Softening.None, Reading.Nominal);
            }
            else if (knownRank < 0 && unknownTurkish < 0 && length - 1 >= floor)
            {
                return new Step(length - 1, '\0');
            }
        }

        // A verb's negative ("beklemedim", "ödemedi") is not its verbal noun with a copula ("bekleme" + dim): when a copula
        // reading ends in ma/me right after a verb root that a verbal suffix reaches, the verb wins.
        if (knownReading is Reading.Copula or Reading.CopulaAfterVowel && knownRank >= 3 && known.Length >= 4
            && form[known.Length - 2] == 'm' && form[known.Length - 1] is 'a' or 'e'
            && (verbalAsWritten & (1UL << (known.Length - 2))) != 0)
        {
            return new Step(known.Length - 2, '\0');
        }

        if (knownRank >= 0)
        {
            return known;
        }

        return unknownTurkish >= 0 ? new Step(unknownTurkish, '\0') : Step.None;
    }

    private static bool IsVowel(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u';

    private static bool IsPlainWord(ReadOnlySpan<char> s)
    {
        if (s.IsEmpty)
        {
            return false;
        }

        foreach (char c in s)
        {
            if (c is < 'a' or > 'z')
            {
                return false;
            }
        }

        return true;
    }

    // Bit n: the first n letters of the current form are a protected root of that kind (Softened: only once their last
    // consonant hardens). Prefixes longer than MaxLookupLength are never roots.
    private readonly record struct Prefixes(ulong Nominal, ulong Verbal, ulong Softened)
    {
        public static Prefixes Of(StemLexicon lexicon, ReadOnlySpan<char> form)
        {
            ulong nominal = 0;
            ulong verbal = 0;
            ulong softened = 0;
            int last = Math.Min(form.Length, MaxLookupLength);
            for (int n = 2; n <= last; n++)
            {
                RootKind kind = lexicon.Kind(form[..n]);
                ulong bit = 1UL << n;
                nominal |= (kind & RootKind.Nominal) != 0 ? bit : 0;
                verbal |= (kind & RootKind.Verbal) != 0 ? bit : 0;
                softened |= (kind & RootKind.Softened) != 0 ? bit : 0;
            }

            return new Prefixes(nominal, verbal, softened);
        }

        public bool IsRoot(int length) => Has(Nominal | Verbal, length);

        public bool IsNominal(int length) => Has(Nominal, length);

        public bool IsVerbal(int length) => Has(Verbal, length);

        public bool IsSoftened(int length) => Has(Softened, length);

        // The longest protected root shorter than the form that the form is, followed by one suffix that may follow a
        // root of its kind (0 if none): "siparisi" is siparis + i, so no strip goes below siparis; "fazlar" is not
        // fazla + r (a verbal suffix after an adjective), so faz + lar stays open.
        public int Floor(StemLexicon lexicon, ReadOnlySpan<char> form)
        {
            int length = form.Length;
            ulong roots = Nominal | Verbal;
            ulong below = length > MaxLookupLength ? roots : roots & ((1UL << length) - 1);
            while (below != 0)
            {
                int root = 63 - BitOperations.LeadingZeroCount(below);
                SuffixKind suffix = lexicon.Suffix(form[root..]);
                SuffixKind fits = (IsNominal(root) ? SuffixKind.Nominal | SuffixKind.NominalAfterVowel | SuffixKind.Past | SuffixKind.CopulaAfterVowel : SuffixKind.None)
                    | (IsVerbal(root) ? SuffixKind.Verbal | SuffixKind.Progressive | SuffixKind.Past : SuffixKind.None);
                if ((suffix & fits) != 0)
                {
                    return root;
                }

                below &= ~(1UL << root);
            }

            return 0;
        }

        private static bool Has(ulong mask, int length) => length <= MaxLookupLength && (mask & (1UL << length)) != 0;
    }

    // How a candidate root was reached: as written, through a regular softening (b→p, g→k), or through t→d.
    private enum Softening
    {
        None,
        Regular,
        OfT,
    }

    // What a candidate strip reads the form as: a noun with a case, plural or possessive; a noun with a copula or
    // person ending; a noun ending in a vowel with the copula "-ydı"; a verb.
    private enum Reading
    {
        Nominal,
        Copula,
        CopulaAfterVowel,
        Verbal,
    }

    // One strip: the length of what is left, and the letter that replaces its last one ('\0': none).
    private readonly record struct Step(int Length, char Last)
    {
        public static Step None => new(-1, '\0');
    }
}
