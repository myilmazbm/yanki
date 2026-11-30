using System.Text;

namespace Yanki.Core.Text;

/// <summary>
/// The one folding of names the protocol defines (docs/protocol.md "Kullanıcı dizini", "Katlama"): the text normalised to
/// NFC (so a name stored decomposed, <c>c</c> U+0327, is found as <c>ç</c> is), every character lower-cased with the
/// invariant culture, then <c>ı</c> and <c>i̇</c> (U+0069 U+0307) become <c>i</c>, <c>ç</c> → <c>c</c>, <c>ğ</c> → <c>g</c>,
/// <c>ö</c> → <c>o</c>, <c>ş</c> → <c>s</c>, <c>ü</c> → <c>u</c>, so "cagla" and "ÇAĞL" find "Çağla". <c>İ</c> (U+0130) also becomes <c>i</c>: .NET's invariant lower-casing leaves it as it is, while the
/// protocol's text (and JavaScript's <c>toLowerCase</c>, which gives <c>i̇</c>) ends at <c>i</c>. Used by the directory search (m3-users: query and stored names alike) and the channel list order
/// (m3-teams: folded title, ordinal). One home, so the two orders and the two matches never differ. Pure, culture
/// independent (never the current culture), thread-safe.
/// </summary>
public static class NameFolding
{
    /// <summary>The folded form of <paramref name="text"/>.</summary>
    /// <param name="text">Any text; the caller trims it first where the protocol says so.</param>
    /// <returns>The folded text; the same instance when nothing changes is not promised.</returns>
    public static string Fold(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        string lower = ToNfc(text).ToLowerInvariant();
        var folded = new StringBuilder(lower.Length);
        for (int i = 0; i < lower.Length; i++)
        {
            char c = lower[i];
            switch (c)
            {
                case 'i' when i + 1 < lower.Length && lower[i + 1] == '̇':
                    folded.Append('i');
                    i++;
                    break;
                case 'ı': // ı
                case 'İ': // İ: .NET's invariant lower-casing keeps it; JavaScript's gives "i̇", which folds to i
                    folded.Append('i');
                    break;
                case 'ç': // ç
                    folded.Append('c');
                    break;
                case 'ğ': // ğ
                    folded.Append('g');
                    break;
                case 'ö': // ö
                    folded.Append('o');
                    break;
                case 'ş': // ş
                    folded.Append('s');
                    break;
                case 'ü': // ü
                    folded.Append('u');
                    break;
                default:
                    folded.Append(c);
                    break;
            }
        }

        return folded.ToString();
    }

    /// <summary>
    /// <paramref name="text"/> in NFC. Text without a character from U+0300 up is NFC already (nothing below U+0300
    /// decomposes in NFC or composes with what precedes it), so the common case is one vectorised scan. A lone surrogate,
    /// which <see cref="string.Normalize(NormalizationForm)"/> rejects, stays as it is and the text around it is normalised
    /// on its own (what JavaScript's <c>normalize</c> does).
    /// </summary>
    private static string ToNfc(string text)
    {
        if (!text.AsSpan().ContainsAnyInRange('\u0300', char.MaxValue))
        {
            return text;
        }

        int invalid = IndexOfLoneSurrogate(text, 0);
        if (invalid < 0)
        {
            return text.IsNormalized(NormalizationForm.FormC) ? text : text.Normalize(NormalizationForm.FormC);
        }

        var normalized = new StringBuilder(text.Length);
        int start = 0;
        while (invalid >= 0)
        {
            normalized.Append(text.AsSpan(start, invalid - start).ToString().Normalize(NormalizationForm.FormC)).Append(text[invalid]);
            start = invalid + 1;
            invalid = IndexOfLoneSurrogate(text, start);
        }

        return normalized.Append(text.AsSpan(start).ToString().Normalize(NormalizationForm.FormC)).ToString();
    }

    private static int IndexOfLoneSurrogate(string text, int start)
    {
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(c))
            {
                return i;
            }
        }

        return -1;
    }
}
