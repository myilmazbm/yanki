namespace Yanki.Search.Tests;

/// <summary>
/// The stemmer as it was before m3-search-stem (commit 2f424bf, src/Yanki.Search/Analysis/TextStemmer.cs), kept verbatim
/// so the example list's "before" numbers stay recomputable. Not used by the product.
/// The stem of one folded token (K9: "toplantıda" finds "toplantı"; docs/m3-plan.md T10). It runs after Turkish
/// lower-casing and ASCII folding, so it sees <c>toplantida</c>, never <c>toplantıda</c>: a light, harmony-blind
/// suffix stripper is what works on text typed without Turkish letters, where the Snowball stemmer's vowel harmony
/// checks fail. The same function stems the indexed text and the query, so a match never depends on the stem being
/// a real word; what it decides is which forms share a stem (recall) and which do not (precision). Over-conflation
/// costs little because exact forms rank first among the results of a day (K9 (a)).
/// </summary>
/// <remarks>
/// Steps: cut at the first apostrophe (<c>ahmet'e</c> → <c>ahmet</c>); tokens with a digit or a letter outside
/// <c>a</c>–<c>z</c> stop there. Then passes of up to <see cref="MaxRounds"/> rounds that strip the longest known
/// Turkish inflectional suffix leaving at least <see cref="MinStem"/> letters, each followed by the English plural
/// (<c>meetings</c> → <c>meeting</c>), repeat until nothing changes (so <c>releases</c> and <c>release</c>,
/// <c>dersler</c> and <c>ders</c> meet); last, a final
/// <c>b</c>/<c>d</c>/<c>g</c> becomes <c>p</c>/<c>t</c>/<c>k</c> (consonant softening: <c>kitabı</c> and <c>kitap</c>,
/// <c>ayağı</c> and <c>ayak</c>). Pure; thread-safe.
/// </remarks>
internal static class LegacyTextStemmer
{
    /// <summary>Fewest letters a strip may leave.</summary>
    internal const int MinStem = 3;

    /// <summary>Most suffixes stripped in one Turkish pass.</summary>
    internal const int MaxRounds = 4;

    // Folded forms (ı→i, ü→u, ö→o, ş→s, ç→c, ğ→g), longest first within the matching loop below. Nominal: plural,
    // possessive, case, relative "ki"; verbal: tense, person, copula. A conservative list: a suffix that is also a
    // frequent word ending in its own right is left out unless it is one vowel (symmetric stripping keeps those
    // consistent).
    private static readonly string[] Suffixes = SortLongestFirst(
    [
        // plural and plural possessive
        "lar", "ler", "lari", "leri", "larin", "lerin", "larinda", "lerinde", "larindan", "lerinden",
        // possessive
        "im", "um", "imiz", "umuz", "iniz", "unuz", "si", "su", "sini", "sunu", "sinin", "sunun", "sinde", "sunda",
        "sinda", "sunde", "sinden", "sundan", "sindan", "sunden",
        // case
        "a", "e", "i", "u", "ya", "ye", "yi", "yu", "in", "un", "nin", "nun", "da", "de", "ta", "te", "dan", "den",
        "tan", "ten", "na", "ne", "ni", "nu", "nda", "nde", "ndan", "nden", "la", "le", "yla", "yle", "ile",
        // relative
        "ki", "daki", "deki", "taki", "teki", "ndaki", "ndeki",
        // verbal
        "iyor", "uyor", "iyorum", "uyorum", "iyoruz", "uyoruz", "iyorsun", "uyorsun", "acak", "ecek", "acag", "eceg",
        "yacak", "yecek", "yacag", "yeceg", "mis", "mus", "ymis", "ymus", "mak", "mek", "di", "du", "ti", "tu",
        "dim", "dum", "tim", "tum", "dik", "duk", "tik", "tuk", "din", "dun", "tin", "tun", "diniz", "dunuz",
        "tiniz", "tunuz", "dir", "dur", "tir", "tur", "ydi", "ydu", "sin", "sun", "siniz", "sunuz", "iz", "uz",
    ]);

    /// <summary>The stem of <paramref name="folded"/>, a token after lower-casing and folding.</summary>
    public static string Stem(string folded)
    {
        ArgumentNullException.ThrowIfNull(folded);
        ReadOnlySpan<char> s = folded.AsSpan();
        int apostrophe = s.IndexOf('\'');
        if (apostrophe > 0)
        {
            s = s[..apostrophe];
        }

        if (!IsPlainWord(s))
        {
            return s.Length == folded.Length ? folded : s.ToString();
        }

        // Turkish suffixes and the English plural alternate until neither changes the token, so a word and its
        // inflected form reach the same stem whichever of the two strips first (dersler/ders, releases/release).
        for (int pass = 0; pass < MaxRounds; pass++)
        {
            ReadOnlySpan<char> turkish = StripTurkish(s);
            ReadOnlySpan<char> english = StripEnglishPlural(turkish, out bool changed);
            if (!changed && turkish.Length == s.Length)
            {
                break;
            }

            s = english;
        }

        if (s.Length >= 2 && s[^1] is 'b' or 'd' or 'g')
        {
            char soft = s[^1] switch { 'b' => 'p', 'd' => 't', _ => 'k' };
            return string.Concat(s[..^1], new ReadOnlySpan<char>(in soft));
        }

        return s.Length == folded.Length ? folded : s.ToString();
    }

    private static ReadOnlySpan<char> StripTurkish(ReadOnlySpan<char> s)
    {
        for (int round = 0; round < MaxRounds; round++)
        {
            bool stripped = false;
            foreach (string suffix in Suffixes)
            {
                if (s.Length - suffix.Length >= MinStem && s.EndsWith(suffix, StringComparison.Ordinal))
                {
                    s = s[..^suffix.Length];
                    stripped = true;
                    break;
                }
            }

            if (!stripped)
            {
                break;
            }
        }

        return s;
    }

    private static ReadOnlySpan<char> StripEnglishPlural(ReadOnlySpan<char> s, out bool changed)
    {
        changed = false;
        if (s.Length >= 5 && s.EndsWith("ies", StringComparison.Ordinal))
        {
            changed = true;
            return string.Concat(s[..^3], "y").AsSpan();
        }

        if (s.Length >= 4 && s[^1] == 's' && s[^2] is not ('s' or 'u' or 'i'))
        {
            changed = true;
            return s[..^1];
        }

        return s;
    }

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

    private static string[] SortLongestFirst(string[] suffixes)
    {
        string[] sorted = [.. suffixes.Distinct(StringComparer.Ordinal)];
        Array.Sort(sorted, static (a, b) => b.Length != a.Length ? b.Length - a.Length : string.CompareOrdinal(a, b));
        return sorted;
    }
}
