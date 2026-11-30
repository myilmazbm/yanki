using System.Globalization;

namespace Yanki.Search.Analysis;

/// <summary>
/// P18 (d): Lucene.NET's <c>TurkishLowerCaseFilter</c> creates the <c>tr</c> culture in its static constructor, which
/// throws in a process with <c>InvariantGlobalization</c> (or one without ICU data), and a culture that is not really
/// Turkish would fold I and İ wrongly. The search index checks this once, before its first analyzer, and fails with a
/// message that names the cause instead of a type initializer exception deep inside a query.
/// </summary>
internal static class TurkishCulture
{
    private static readonly Lazy<bool> Checked = new(Check);

    /// <summary>Throws <see cref="InvalidOperationException"/> unless the <c>tr</c> culture lower-cases like Turkish.</summary>
    public static void EnsureAvailable() => _ = Checked.Value;

    private static bool Check()
    {
        CultureInfo turkish;
        try
        {
            turkish = CultureInfo.GetCultureInfo("tr");
        }
        catch (CultureNotFoundException ex)
        {
            throw new InvalidOperationException(Message, ex);
        }

        // Invariant mode (where predefined cultures are not enforced) hands out a culture named "tr" with invariant
        // casing; Turkish casing maps I to dotless ı and İ to i.
        if (!string.Equals("I".ToLower(turkish), "ı", StringComparison.Ordinal)
            || !string.Equals("İ".ToLower(turkish), "i", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(Message);
        }

        return true;
    }

    private const string Message =
        "The search index needs the 'tr' culture with Turkish casing (docs/m3-plan.md P18 (d)): yanki.exe must not run with "
        + "InvariantGlobalization and needs the operating system's globalization data.";
}
