using System.Text;

namespace Yanki.Core.Text;

/// <summary>
/// The one folding of names the protocol defines (docs/protocol.md "Kullanıcı dizini", "Katlama"): every character
/// lower-cased with the invariant culture, then <c>ı</c> and <c>i̇</c> (U+0069 U+0307) become <c>i</c>, <c>ç</c> → <c>c</c>,
/// <c>ğ</c> → <c>g</c>, <c>ö</c> → <c>o</c>, <c>ş</c> → <c>s</c>, <c>ü</c> → <c>u</c>, so "cagla" and "ÇAĞL" find
/// "Çağla". <c>İ</c> (U+0130) also becomes <c>i</c>: .NET's invariant lower-casing leaves it as it is, while the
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

        string lower = text.ToLowerInvariant();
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
}
