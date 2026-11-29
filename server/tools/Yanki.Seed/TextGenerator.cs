using System.Text;

namespace Yanki.Seed;

/// <summary>
/// Message bodies that look like Turkish chat text to the storage engine: word lengths and letter frequencies of
/// Turkish prose including <c>ç ğ ı ö ş ü</c>, spaces and some punctuation, so page and Unicode compression see a
/// realistic byte mix (<c>docs/m2-measurements.md</c> measured the same shape). Not readable text, never real data.
/// </summary>
internal static class TextGenerator
{
    // Letters weighted by their approximate frequency in Turkish text (percent x 10).
    private static readonly (char Letter, int Weight)[] Letters =
    [
        ('a', 119), ('e', 91), ('i', 86), ('n', 72), ('r', 69), ('l', 59), ('ı', 51), ('k', 47), ('d', 47),
        ('m', 38), ('y', 33), ('u', 32), ('t', 30), ('s', 30), ('b', 28), ('o', 25), ('ü', 19), ('ş', 18),
        ('z', 15), ('g', 13), ('ç', 12), ('h', 11), ('ğ', 11), ('v', 10), ('c', 10), ('ö', 8), ('p', 8),
        ('f', 4), ('j', 1),
    ];

    private static readonly char[] Table = BuildTable();

    /// <summary>A body of the log-normal length the parameters describe, at most 4,000 UTF-16 units.</summary>
    public static string Body(ref SplitMix rng, int median, double sigma)
    {
        double length = median * Math.Exp(sigma * rng.NextGaussian());
        int target = (int)Math.Clamp(Math.Round(length), 1, 4_000);
        var text = new StringBuilder(target);
        bool sentenceStart = true;
        while (text.Length < target)
        {
            int word = 1 + (int)Math.Min(12, -Math.Log(rng.NextOpenDouble()) * 5.5);
            for (int i = 0; i < word && text.Length < target; i++)
            {
                char c = Table[rng.NextInt(Table.Length)];
                text.Append(sentenceStart && i == 0 ? char.ToUpperInvariant(c) : c);
            }

            sentenceStart = false;
            if (text.Length >= target)
            {
                break;
            }

            double punctuation = rng.NextDouble();
            if (punctuation < 0.06)
            {
                text.Append('.');
                sentenceStart = true;
            }
            else if (punctuation < 0.09)
            {
                text.Append(',');
            }

            if (text.Length < target)
            {
                text.Append(' ');
            }
        }

        return text.ToString(0, Math.Min(text.Length, target));
    }

    private static char[] BuildTable()
    {
        var table = new List<char>();
        foreach ((char letter, int weight) in Letters)
        {
            for (int i = 0; i < weight; i++)
            {
                table.Add(letter);
            }
        }

        return [.. table];
    }
}
