using System.Collections.Frozen;

namespace Yanki.Search.Analysis;

/// <summary>
/// What <see cref="TextStemmer"/> knows about Turkish words: the protected roots (<see cref="TurkishRoots"/>), the
/// stems a vowel drop or a doubled consonant leaves (<c>izn</c> → <c>izin</c>, <c>hakk</c> → <c>hak</c>) and the
/// suffixes with the kind of root each may follow. All in folded form (ı→i, ş→s, ğ→g, ü→u, ö→o, ç→c), the form the
/// analysis chain hands the stemmer. Immutable; thread-safe; built once per process (about 3,000 short strings).
/// </summary>
internal sealed class StemLexicon
{
    private readonly FrozenDictionary<string, RootKind> _roots;
    private readonly FrozenDictionary<string, RootKind>.AlternateLookup<ReadOnlySpan<char>> _rootLookup;
    private readonly FrozenDictionary<string, string> _aliases;
    private readonly FrozenDictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _aliasLookup;
    private readonly FrozenDictionary<string, SuffixKind> _suffixes;
    private readonly FrozenDictionary<string, SuffixKind>.AlternateLookup<ReadOnlySpan<char>> _suffixLookup;

    private StemLexicon(Dictionary<string, RootKind> roots, Dictionary<string, string> aliases)
    {
        _roots = roots.ToFrozenDictionary(StringComparer.Ordinal);
        _rootLookup = _roots.GetAlternateLookup<ReadOnlySpan<char>>();
        _aliases = aliases.ToFrozenDictionary(StringComparer.Ordinal);
        _aliasLookup = _aliases.GetAlternateLookup<ReadOnlySpan<char>>();
        _suffixes = BuildSuffixes().ToFrozenDictionary(StringComparer.Ordinal);
        _suffixLookup = _suffixes.GetAlternateLookup<ReadOnlySpan<char>>();
        MaxSuffixLength = _suffixes.Keys.Max(s => s.Length);
    }

    /// <summary>
    /// Nouns whose last vowel drops or whose last consonant doubles before a vowel-initial suffix: the stem such a
    /// suffix leaves, and the root ("izni", "izne" → izn → izin; "hakkı" → hakk → hak).
    /// </summary>
    internal static readonly (string Stem, string Root)[] Alternations =
    [
        ("kayd", "kayıt"), ("ism", "isim"), ("şehr", "şehir"), ("fikr", "fikir"), ("vakt", "vakit"), ("ağz", "ağız"),
        ("akl", "akıl"), ("burn", "burun"), ("oğl", "oğul"), ("emr", "emir"), ("keyf", "keyif"), ("kayb", "kayıp"),
        ("hükm", "hüküm"), ("sabr", "sabır"), ("izn", "izin"), ("nakl", "nakil"), ("şekl", "şekil"), ("boyn", "boyun"),
        ("karn", "karın"), ("hakk", "hak"), ("hiss", "his"), ("redd", "ret"), ("hatt", "hat"), ("zamm", "zam"),
        ("aff", "af"), ("sırr", "sır"), ("seyr", "seyir"), ("devr", "devir"), ("nesl", "nesil"), ("kasd", "kasıt"),
        ("metn", "metin"), ("resm", "resim"), ("zihn", "zihin"), ("kısm", "kısım"), ("beyn", "beyin"), ("ömr", "ömür"),
        ("göğs", "göğüs"), ("suy", "su"),
    ];

    /// <summary>The product's lexicon: the protected roots and the stems of vowel drops and doubled consonants.</summary>
    public static StemLexicon Default { get; } = Build(TurkishRoots.Nominal, TurkishRoots.Verbal, Alternations);

    /// <summary>No protected root: the suffix rules alone (what a word the lists do not know goes through).</summary>
    internal static StemLexicon Empty { get; } = new([], []);

    /// <summary>The longest suffix the lexicon knows.</summary>
    public int MaxSuffixLength { get; }

    /// <summary>How many protected roots (folded, distinct) the lexicon holds.</summary>
    internal int RootCount => _roots.Count;

    /// <summary>The stems of vowel drops and doubled consonants, folded, with the root each belongs to.</summary>
    internal IReadOnlyDictionary<string, string> Aliases => _aliases;

    /// <summary>The protected roots, folded, with their kinds.</summary>
    internal IReadOnlyDictionary<string, RootKind> Roots => _roots;

    /// <summary>
    /// The kind of root <paramref name="s"/> is: itself a protected root, the stem of a vowel drop or a doubled consonant
    /// (nominal), or a protected root once a final <c>b</c>/<c>d</c>/<c>g</c> hardens (<c>kitab</c>, <c>gid</c>).
    /// </summary>
    public RootKind Kind(ReadOnlySpan<char> s)
    {
        if (s.Length < 2)
        {
            return RootKind.None;
        }

        RootKind kind = _rootLookup.TryGetValue(s, out RootKind direct) ? direct : RootKind.None;
        if (_aliasLookup.ContainsKey(s))
        {
            kind |= RootKind.Nominal;
        }

        char hard = Harden(s[^1]);
        if (kind == RootKind.None && hard != s[^1])
        {
            Span<char> hardened = s.Length <= 64 ? stackalloc char[s.Length] : new char[s.Length];
            s.CopyTo(hardened);
            hardened[^1] = hard;
            RootKind soft = _rootLookup.TryGetValue(hardened, out RootKind found) ? found : RootKind.None;
            soft &= Softens(s) ? RootKind.Nominal | RootKind.Verbal : RootKind.Verbal;
            if (soft != RootKind.None)
            {
                kind = soft | RootKind.Softened;
            }
        }

        return kind;
    }

    /// <summary>
    /// The root <paramref name="s"/> stands for when it is not itself a protected root: the full form of a vowel drop
    /// or a doubled consonant, or the hardened form; null when <paramref name="s"/> is a root or unknown.
    /// </summary>
    public string? Canonical(ReadOnlySpan<char> s)
    {
        if (_rootLookup.ContainsKey(s))
        {
            return null;
        }

        if (_aliasLookup.TryGetValue(s, out string? alias))
        {
            return alias;
        }

        char hard = s.IsEmpty ? '\0' : Harden(s[^1]);
        if (s.Length >= 2 && hard != s[^1])
        {
            string hardened = string.Concat(s[..^1], new ReadOnlySpan<char>(in hard));
            if (_roots.TryGetValue(hardened, out RootKind kind) && (Softens(s) || (kind & RootKind.Verbal) != 0))
            {
                return hardened;
            }
        }

        return null;
    }

    /// <summary>The kinds of the suffix <paramref name="s"/>, or <see cref="SuffixKind.None"/>.</summary>
    public SuffixKind Suffix(ReadOnlySpan<char> s) => _suffixLookup.TryGetValue(s, out SuffixKind kind) ? kind : SuffixKind.None;

    /// <summary>
    /// Whether a noun ending like <paramref name="s"/> softens its last consonant before a vowel: nouns of two syllables
    /// or more do (kitap → kitabı, ayak → ayağı), one-syllable nouns do not (alt → altı, süt → sütü) except after
    /// <c>n</c> (renk → rengi). So "aldı" never reads as alt + ı, nor "suda" as süt + a. One-syllable verb roots in
    /// <c>t</c> do soften (git → gidiyor, et → ediyor), so a verb root is always looked up softened.
    /// </summary>
    private static bool Softens(ReadOnlySpan<char> s) =>
        s.Length >= 2 && (s[^2] == 'n' || s[..^1].IndexOfAny("aeiou") != s[..^1].LastIndexOfAny("aeiou"));

    /// <summary>Consonant softening read backwards: <c>b</c>→<c>p</c>, <c>d</c>→<c>t</c>, <c>g</c>→<c>k</c>.</summary>
    public static char Harden(char c) => c switch { 'b' => 'p', 'd' => 't', 'g' => 'k', _ => c };

    /// <summary>Folds a lower-case Turkish word the way the analysis chain's ASCII folding does.</summary>
    internal static string Fold(string word)
    {
        Span<char> folded = word.Length <= 64 ? stackalloc char[word.Length] : new char[word.Length];
        for (int i = 0; i < word.Length; i++)
        {
            folded[i] = word[i] switch
            {
                'ı' or 'î' => 'i',
                'ş' => 's',
                'ğ' => 'g',
                'ü' or 'û' => 'u',
                'ö' => 'o',
                'ç' => 'c',
                'â' => 'a',
                _ => word[i],
            };
        }

        return folded.ToString();
    }

    internal static StemLexicon Build(string nominal, string verbal, IEnumerable<(string Stem, string Root)> alternations)
    {
        var roots = new Dictionary<string, RootKind>(StringComparer.Ordinal);
        void Add(string list, RootKind kind)
        {
            foreach (string word in list.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                string folded = Fold(word);
                roots[folded] = roots.GetValueOrDefault(folded) | kind;
            }
        }

        Add(nominal, RootKind.Nominal);
        Add(verbal, RootKind.Verbal);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string stem, string root) in alternations)
        {
            string foldedRoot = Fold(root);
            aliases[Fold(stem)] = foldedRoot;
            roots[foldedRoot] = roots.GetValueOrDefault(foldedRoot) | RootKind.Nominal;
        }

        return new StemLexicon(roots, aliases);
    }

    private static Dictionary<string, SuffixKind> BuildSuffixes()
    {
        var suffixes = new Dictionary<string, SuffixKind>(StringComparer.Ordinal);
        void Add(SuffixKind kind, params string[] list)
        {
            foreach (string suffix in list)
            {
                suffixes[suffix] = suffixes.GetValueOrDefault(suffix) | kind;
            }
        }

        // Nominal: plural, possessive, case, relative "ki". Folded, so one entry covers both
        // vowels of a harmony pair that fold together (ı/i, u/ü).
        Add(
            SuffixKind.Nominal,
            "lar", "ler", "lari", "leri", "larin", "lerin", "larini", "lerini", "larina", "lerine", "larinda", "lerinde",
            "larindan", "lerinden", "larinin", "lerinin", "lara", "lere", "larda", "lerde", "lardan", "lerden", "larla",
            "lerle", "larimiz", "lerimiz", "lariniz", "leriniz",
            "im", "um", "imiz", "umuz", "iniz", "unuz", "si", "su", "sini", "sunu", "sinin", "sunun", "sine", "sune",
            "sina", "suna", "sinde", "sunda", "sinda", "sunde", "sinden", "sundan", "sindan", "sunden", "siyla", "siyle",
            "suyla", "suyle", "ini", "unu", "ine", "une", "ina", "una", "inde", "unda", "inda", "unde", "inden", "undan",
            "indan", "unden", "inin", "unun", "iyle", "uyla",
            "a", "e", "i", "u", "ya", "ye", "yi", "yu", "in", "un", "nin", "nun", "da", "de", "ta", "te", "dan", "den",
            "tan", "ten", "na", "ne", "ni", "nu", "nda", "nde", "ndan", "nden", "la", "le", "yla", "yle",
            "ki", "ku", "daki", "deki", "taki", "teki", "ndaki", "ndeki");

        // The copula after a vowel ("kapıydı", "masaysa"): down to a known noun ending in a vowel, a reading that counts
        // no more than a verb's, so a longer root reached through "-dı" wins ("yaydı" → yay, not ya); at an unknown
        // stem, like a nominal suffix.
        Add(
            SuffixKind.CopulaAfterVowel,
            "ydi", "ydu", "ymis", "ymus", "ysa", "yse", "yim", "yum", "yiz", "yuz", "ydim", "ydum", "ydik", "yduk", "ydin",
            "ydun", "ydiniz", "ydunuz");

        // The possessive after a vowel ("kredim", "masan", "faturamız"): one consonant, so only at a known root.
        Add(SuffixKind.NominalAfterVowel, "m", "n", "miz", "muz", "niz", "nuz");

        // Past tense, copula and person endings: at a known verb root or a known noun ("geldi", "vardı", "hazırız").
        Add(
            SuffixKind.Past,
            "di", "du", "ti", "tu", "dim", "dum", "tim", "tum", "dik", "duk", "tik", "tuk", "din", "dun", "tin", "tun",
            "diniz", "dunuz", "tiniz", "tunuz", "iz", "uz", "sin", "sun", "siniz", "sunuz");

        // The copula "-dır": only at a known noun (a verb root before "dır" is a causative: "bildir" is not bil + dir).
        Add(SuffixKind.Copula, "dir", "dur", "tir", "tur");

        // Verbal: only at a known verb root.
        Add(
            SuffixKind.Verbal,
            "mak", "mek", "ma", "me", "maya", "meye", "mayi", "meyi", "mada", "mede", "madan", "meden", "makta", "mekte",
            "masi", "mesi", "masini", "mesini",
            "acak", "ecek", "yacak", "yecek", "acag", "eceg", "yacag", "yeceg", "acagim", "ecegim", "acagiz", "ecegiz",
            "yacagim", "yecegim", "yacagiz", "yecegiz", "acaksin", "eceksin", "yacaksin", "yeceksin", "acakti", "ecekti",
            "yacakti", "yecekti", "acagi", "ecegi", "yacagi", "yecegi",
            "mis", "mus", "misti", "mustu", "mistim", "mustum", "mistik", "mustuk",
            "amadi", "emedi", "amadim", "emedim", "amadik", "emedik", "amaz", "emez", "amiyor", "emiyor", "amiyorum",
            "emiyorum", "yamadi", "yemedi", "yamadim", "yemedim", "yamaz", "yemez", "yamiyor", "yemiyor",
            "maz", "mez", "mam", "mem", "mayiz", "meyiz", "mazsin", "mezsin",
            "madi", "medi", "madim", "medim", "madik", "medik", "madin", "medin", "madiniz", "mediniz",
            "mayacak", "meyecek", "mayacag", "meyeceg", "mamis", "memis",
            "miyor", "muyor", "miyorum", "muyorum", "miyoruz", "muyoruz", "miyorsun", "muyorsun", "miyordu", "muyordu",
            "sin", "sun", "siniz", "sunuz", "in", "un", "iniz", "unuz", "yin", "yun", "yiniz", "yunuz", "mayin", "meyin",
            "alim", "elim", "yalim", "yelim", "ayim", "eyim",
            "yayim", "yeyim",
            "ip", "up", "yip", "yup", "inca", "ince", "unca", "unce", "yinca", "yince", "yunca", "yunce", "arak", "erek",
            "yarak", "yerek", "an", "en", "yan", "yen",
            "digi", "dugu", "tigi", "tugu", "digim", "dugum", "tigim", "tugum", "digimiz", "dugumuz", "tigimiz", "tugumuz",
            "digini", "dugunu", "tigini", "tugunu", "diginiz", "dugunuz",
            "sa", "se", "abilir", "ebilir", "yabilir", "yebilir", "mali", "meli", "maliyim", "meliyim", "maliyiz", "meliyiz",
            "yor", "yorum", "yoruz", "yorsun", "yorsunuz", "yordu", "yordum", "yorduk");

        // The aorist with its person endings ("gelir", "bekler", "gelirim", "konuşuruz", "gelirken").
        foreach (string aorist in (string[])["ir", "ur", "ar", "er", "r"])
        {
            Add(SuffixKind.Verbal, aorist);
            foreach (string person in (string[])["im", "um", "iz", "uz", "sin", "sun", "siniz", "sunuz", "di", "du", "ken", "sa", "se"])
            {
                Add(SuffixKind.Verbal, aorist + person);
            }
        }

        // The conditional with its person endings ("isterseniz", "gelirsen", "gelsek").
        foreach (string conditional in (string[])["sa", "se", "irsa", "irse", "ursa", "urse", "arsa", "erse", "rsa", "rse"])
        {
            foreach (string person in (string[])["m", "n", "k", "niz", "nuz"])
            {
                Add(SuffixKind.Verbal, conditional + person);
            }
        }

        // The passive with tense ("gönderildi", "onaylandı", "okundu", "yapılıyor", "eklenecek").
        foreach (string passive in (string[])["il", "ul", "in", "un", "n"])
        {
            foreach (string tense in (string[])["di", "du", "iyor", "uyor", "acak", "ecek", "mis", "mus", "ir", "ur", "mali", "meli", "masi", "mesi", "mak", "mek", "madi", "medi", "mamis", "memis", "miyor", "muyor", "mayacak", "meyecek", "maz", "mez"])
            {
                Add(SuffixKind.Verbal, passive + tense);
            }
        }

        // The progressive: at a known verb root, or at one whose last vowel narrowed before it ("bekliyor" → bekle,
        // "anlıyor" → anla, "söylüyor" → söyle).
        Add(
            SuffixKind.Progressive,
            "iyor", "uyor", "iyorum", "uyorum", "iyoruz", "uyoruz", "iyorsun", "uyorsun", "iyorsunuz", "uyorsunuz",
            "iyordu", "uyordu", "iyordum", "uyordum", "iyorduk", "uyorduk", "iyormus", "uyormus", "iyorken", "uyorken");
        return suffixes;
    }
}

/// <summary>What a protected root is.</summary>
[Flags]
internal enum RootKind : byte
{
    None = 0,

    /// <summary>A noun, adjective, adverb, pronoun form, number, place name or loan word.</summary>
    Nominal = 1,

    /// <summary>A verb root.</summary>
    Verbal = 2,

    /// <summary>Not a root as written, only once its final <c>b</c>/<c>d</c>/<c>g</c> hardens (<c>kitab</c>, <c>gid</c>).</summary>
    Softened = 4,
}

/// <summary>Which roots a suffix may be stripped down to (a suffix string may have several kinds).</summary>
[Flags]
internal enum SuffixKind : byte
{
    None = 0,

    /// <summary>Plural, possessive, case: down to a known noun, or to any stem of three letters or more that keeps the longest known root it starts with.</summary>
    Nominal = 1,

    /// <summary>The possessive after a vowel: only down to a known noun ending in a vowel.</summary>
    NominalAfterVowel = 2,

    /// <summary>Past tense, copula or person ending: only down to a known noun or verb root.</summary>
    Past = 4,

    /// <summary>A verbal suffix: only down to a known verb root.</summary>
    Verbal = 8,

    /// <summary>The progressive: down to a known verb root, also one whose last vowel narrowed (a or e restored).</summary>
    Progressive = 16,

    /// <summary>The copula "-dır" ("tamamdır", "hazırdır"): only down to a known noun.</summary>
    Copula = 32,

    /// <summary>
    /// The copula after a vowel ("kapıydı", "masaysa"): down to a known noun ending in a vowel (ranked no higher than a
    /// verbal reading), or like a nominal suffix to an unknown stem.
    /// </summary>
    CopulaAfterVowel = 64,
}
