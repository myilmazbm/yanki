using System.Globalization;
using System.Reflection;
using System.Text;

using Yanki.Seed;

namespace Yanki.SearchBench;

/// <summary>
/// Chat message bodies with a realistic word distribution for search measurements (docs/m3-plan.md section 6):
/// real Turkish and English words drawn by Zipf rank, Turkish nouns and verbs inflected with vowel harmony, given
/// names (some with an apostrophe suffix), numbers, codes, links, emoji, a share of messages typed without Turkish
/// letters and a small rate of typos (the long tail of the term dictionary). Body length follows M2's seed
/// distribution (log-normal, median 40, sigma 1.0, at most 4,000 UTF-16 units, 1 % long pastes). Deterministic:
/// the same generator state gives the same text on any machine. Not readable prose and never real data.
/// </summary>
internal sealed class RealisticText
{
    private const double TokenZipf = 1.0;
    private const double NameZipf = 0.6; // also the technical words: a flat head, no single word dominates

    // English words mixed into Turkish messages are technical words, not the English function words that lead
    // the list (those appear only in English messages).
    private const int EnglishFunctionWords = 25;

    private static readonly string[] NounForms = ["", "acc", "dat", "loc", "abl", "gen", "pl", "pl-loc", "poss1", "poss3", "with"];
    private static readonly double[] NounWeights = [45, 10, 8, 10, 5, 4, 8, 2, 4, 4, 2];
    private static readonly string[] VerbForms = ["prog", "prog1", "prog1pl", "past", "past1", "past1pl", "fut", "fut1", "opt", "imp", "inf", "negpast", "evid"];
    private static readonly double[] VerbWeights = [10, 10, 5, 10, 10, 5, 5, 5, 10, 10, 8, 6, 6];
    private static readonly string[] Emoji = ["\U0001F44D", "\U0001F642", "\U0001F602", "\U0001F64F", "❤️", "\U0001F389", "\U0001F914", "✅"];

    private readonly Lemma[] _turkish;
    private readonly ZipfTable _turkishRank;
    private readonly string[] _english;
    private readonly ZipfTable _englishRank;
    private readonly ZipfTable _technicalRank;
    private readonly string[] _names;
    private readonly ZipfTable _nameRank;
    private readonly WeightedTable _nounForm = new(NounWeights);
    private readonly WeightedTable _verbForm = new(VerbWeights);

    public RealisticText()
    {
        _turkish = [.. ReadList("tr").Select(Lemma.Parse).DistinctBy(l => l.Text)];
        _english = [.. ReadList("en").Distinct(StringComparer.Ordinal)];
        _names = [.. ReadList("names").Distinct(StringComparer.Ordinal)];
        _turkishRank = new ZipfTable(_turkish.Length, TokenZipf);
        _englishRank = new ZipfTable(_english.Length, TokenZipf);
        _technicalRank = new ZipfTable(_english.Length - EnglishFunctionWords, NameZipf);
        _nameRank = new ZipfTable(_names.Length, NameZipf);
    }

    public int VocabularySize => _turkish.Length + _english.Length + _names.Length;

    /// <summary>One message body.</summary>
    public string Body(ref SplitMix rng)
    {
        int target;
        if (rng.NextDouble() < 0.01)
        {
            target = 400 + rng.NextInt(3_601);
        }
        else
        {
            double length = 40 * Math.Exp(1.0 * rng.NextGaussian());
            target = (int)Math.Clamp(Math.Round(length), 1, 4_000);
        }

        bool english = rng.NextDouble() < 0.08;
        bool ascii = !english && rng.NextDouble() < 0.15;
        var text = new StringBuilder(target + 16);
        bool sentenceStart = true;
        if (rng.NextDouble() < 0.01)
        {
            text.Append(CultureInfo.InvariantCulture, $"https://intranet.corp.example/{(english ? "docs" : "belge")}/{rng.NextInt(100_000)} ");
        }

        while (text.Length < target)
        {
            string token = NextToken(ref rng, english);
            if (rng.NextDouble() < 0.01 && token.Length > 4)
            {
                token = Typo(token, ref rng);
            }

            if (sentenceStart && token.Length > 0 && char.IsLower(token[0]))
            {
                token = Capitalize(token);
            }

            text.Append(token);
            sentenceStart = false;
            double punctuation = rng.NextDouble();
            if (punctuation < 0.07)
            {
                text.Append(rng.NextDouble() < 0.8 ? '.' : '?');
                sentenceStart = true;
            }
            else if (punctuation < 0.10)
            {
                text.Append(',');
            }

            text.Append(' ');
        }

        if (rng.NextDouble() < 0.04)
        {
            text.Append(Emoji[rng.NextInt(Emoji.Length)]);
        }

        string body = text.ToString().TrimEnd();
        return ascii ? Asciify(body) : body;
    }

    private string NextToken(ref SplitMix rng, bool english)
    {
        double kind = rng.NextDouble();
        if (english)
        {
            return kind < 0.03 ? _names[_nameRank.Next(ref rng)] : _english[_englishRank.Next(ref rng)];
        }

        if (kind < 0.025)
        {
            string name = _names[_nameRank.Next(ref rng)];
            return rng.NextDouble() < 0.3 ? name + "'" + NameSuffix(name, ref rng) : name;
        }

        if (kind < 0.045)
        {
            return Number(ref rng);
        }

        if (kind < 0.05)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(rng.NextDouble() < 0.5 ? "PRJ" : "TKT")}-{rng.NextInt(20_000)}");
        }

        if (kind < 0.09)
        {
            return _english[EnglishFunctionWords + _technicalRank.Next(ref rng)];
        }

        Lemma lemma = _turkish[_turkishRank.Next(ref rng)];
        return lemma.Class switch
        {
            'n' => Inflect.Noun(lemma.Text, lemma.Softens, NounForms[_nounForm.Next(ref rng)]),
            'v' => Inflect.Verb(lemma.Text, VerbForms[_verbForm.Next(ref rng)]),
            _ => lemma.Text,
        };
    }

    private static string NameSuffix(string name, ref SplitMix rng)
    {
        string[] forms = ["dat", "gen", "acc", "with"];
        string form = forms[rng.NextInt(forms.Length)];
        return Inflect.Noun(name.ToLowerInvariant(), false, form)[name.Length..];
    }

    private static string Number(ref SplitMix rng)
    {
        double shape = rng.NextDouble();
        if (shape < 0.5)
        {
            return (1 + rng.NextInt(30)).ToString(CultureInfo.InvariantCulture);
        }

        if (shape < 0.8)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{rng.NextInt(24):00}:{rng.NextInt(4) * 15:00}");
        }

        return rng.NextInt(1_000_000).ToString(CultureInfo.InvariantCulture);
    }

    private static string Typo(string token, ref SplitMix rng)
    {
        int at = 1 + rng.NextInt(token.Length - 2);
        if (rng.NextDouble() < 0.5)
        {
            return token.Remove(at, 1);
        }

        char[] chars = token.ToCharArray();
        (chars[at], chars[at + 1]) = (chars[at + 1], chars[at]);
        return new string(chars);
    }

    private static string Capitalize(string token)
    {
        char first = token[0] == 'i' ? 'İ' : char.ToUpperInvariant(token[0]);
        return first + token[1..];
    }

    private static string Asciify(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            builder.Append(c switch
            {
                'ç' => 'c',
                'Ç' => 'C',
                'ğ' => 'g',
                'Ğ' => 'G',
                'ı' => 'i',
                'İ' => 'I',
                'ö' => 'o',
                'Ö' => 'O',
                'ş' => 's',
                'Ş' => 'S',
                'ü' => 'u',
                'Ü' => 'U',
                _ => c,
            });
        }

        return builder.ToString();
    }

    private static List<string> ReadList(string name)
    {
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Yanki.SearchBench.Words.{name}.txt")
            ?? throw new InvalidOperationException($"Word list '{name}' is not embedded.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0 && line[0] != '#')
            {
                lines.Add(line.Replace('_', ' '));
            }
        }

        return lines;
    }

    private readonly record struct Lemma(string Text, char Class, bool Softens)
    {
        public static Lemma Parse(string line)
        {
            string[] parts = line.Split('\t');
            string kind = parts.Length > 1 ? parts[1] : "f";
            return new Lemma(parts[0], kind[0], kind == "ns");
        }
    }
}

/// <summary>Turkish suffixes with two- and four-way vowel harmony, consonant assimilation and final softening.</summary>
internal static class Inflect
{
    private const string Vowels = "aeıioöuü";
    private const string Hard = "fstkçşhp";

    public static string Noun(string stem, bool softens, string form)
    {
        if (form.Length == 0)
        {
            return stem;
        }

        char last = LastVowel(stem);
        char a = A(last);
        char i = I(last);
        bool endsVowel = Vowels.Contains(stem[^1], StringComparison.Ordinal);
        char d = Hard.Contains(stem[^1], StringComparison.Ordinal) ? 't' : 'd';
        string soft = softens ? Soften(stem) : stem;
        return form switch
        {
            "acc" => endsVowel ? $"{stem}y{i}" : $"{soft}{i}",
            "dat" => endsVowel ? $"{stem}y{a}" : $"{soft}{a}",
            "loc" => $"{stem}{d}{a}",
            "abl" => $"{stem}{d}{a}n",
            "gen" => endsVowel ? $"{stem}n{i}n" : $"{soft}{i}n",
            "pl" => $"{stem}l{a}r",
            "pl-loc" => $"{stem}l{a}rd{a}",
            "poss1" => endsVowel ? $"{stem}m" : $"{soft}{i}m",
            "poss3" => endsVowel ? $"{stem}s{i}" : $"{soft}{i}",
            "with" => endsVowel ? $"{stem}yl{a}" : $"{stem}l{a}",
            _ => stem,
        };
    }

    public static string Verb(string stem, string form)
    {
        char last = LastVowel(stem);
        char a = A(last);
        char i = I(last);
        bool endsVowel = Vowels.Contains(stem[^1], StringComparison.Ordinal);
        char d = Hard.Contains(stem[^1], StringComparison.Ordinal) ? 't' : 'd';
        string y = endsVowel ? "y" : string.Empty;
        string progressive = endsVowel ? $"{stem[..^1]}{I(LastVowel(stem[..^1]))}yor" : $"{stem}{i}yor";
        char pastI = I(last);
        return form switch
        {
            "prog" => progressive,
            "prog1" => progressive + "um",
            "prog1pl" => progressive + "uz",
            "past" => $"{stem}{d}{pastI}",
            "past1" => $"{stem}{d}{pastI}m",
            "past1pl" => $"{stem}{d}{pastI}k",
            "fut" => $"{stem}{y}{a}c{a}k",
            "fut1" => $"{stem}{y}{a}c{a}ğ{I(a)}m",
            "opt" => $"{stem}{y}{a}l{I(a)}m",
            "imp" => $"{stem}{y}{i}n",
            "inf" => $"{stem}m{a}k",
            "negpast" => $"{stem}m{a}d{I(a)}",
            "evid" => $"{stem}m{i}ş",
            _ => stem,
        };
    }

    private static string Soften(string stem) => stem[^1] switch
    {
        'p' => stem[..^1] + "b",
        'ç' => stem[..^1] + "c",
        't' => stem[..^1] + "d",
        'k' => stem[..^1] + (stem.Length > 1 && Vowels.Contains(stem[^2], StringComparison.Ordinal) ? "ğ" : "k"),
        _ => stem,
    };

    private static char LastVowel(string text)
    {
        for (int k = text.Length - 1; k >= 0; k--)
        {
            if (Vowels.Contains(text[k], StringComparison.Ordinal))
            {
                return text[k];
            }
        }

        return 'e';
    }

    private static char A(char vowel) => vowel is 'a' or 'ı' or 'o' or 'u' ? 'a' : 'e';

    private static char I(char vowel) => vowel switch
    {
        'a' or 'ı' => 'ı',
        'o' or 'u' => 'u',
        'ö' or 'ü' => 'ü',
        _ => 'i',
    };
}

/// <summary>Draws a rank in [0, n) with probability proportional to (rank + 1)^-s, by binary search over the CDF.</summary>
internal sealed class ZipfTable
{
    private readonly double[] _cdf;

    public ZipfTable(int n, double s)
    {
        _cdf = new double[n];
        double sum = 0;
        for (int k = 0; k < n; k++)
        {
            sum += Math.Pow(k + 1, -s);
            _cdf[k] = sum;
        }

        for (int k = 0; k < n; k++)
        {
            _cdf[k] /= sum;
        }
    }

    public int Next(ref SplitMix rng)
    {
        int at = Array.BinarySearch(_cdf, rng.NextDouble());
        return Math.Min(at < 0 ? ~at : at, _cdf.Length - 1);
    }
}

/// <summary>Draws an index with probability proportional to the given weights.</summary>
internal sealed class WeightedTable
{
    private readonly double[] _cdf;

    public WeightedTable(IReadOnlyList<double> weights)
    {
        _cdf = new double[weights.Count];
        double sum = 0;
        for (int k = 0; k < weights.Count; k++)
        {
            sum += weights[k];
            _cdf[k] = sum;
        }

        for (int k = 0; k < _cdf.Length; k++)
        {
            _cdf[k] /= sum;
        }
    }

    public int Next(ref SplitMix rng)
    {
        int at = Array.BinarySearch(_cdf, rng.NextDouble());
        return Math.Min(at < 0 ? ~at : at, _cdf.Length - 1);
    }
}
