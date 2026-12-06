using System.Text;
using System.Text.RegularExpressions;
using Yanki.Server.Endpoints.Files;

namespace Yanki.UnitTests.Files;

/// <summary>
/// The download's <c>Content-Disposition</c> (docs/protocol.md "İndirme ve önizleme (T11)") for names a hostile uploader
/// could choose: whatever the name, the header is printable ASCII, the quoted fallback holds no quote, backslash, percent,
/// separator or control, and the extended value decodes to the name itself.
/// </summary>
public sealed partial class AttachmentDispositionTests
{
    public static TheoryData<string> HostileNames => new()
    {
        "a\r\nSet-Cookie: x=1.pdf",
        "\"; filename=evil.exe; x=\".png",
        "..\\..\\windows\\system32\\a.dll",
        "100%25.txt",
        "rapor\u202Egnp.exe",
        "дом.pdf",
        "😀😀",
        "...",
        "\ud800lonely.txt",
        new string('ğ', 100),
    };

    [Theory]
    [MemberData(nameof(HostileNames))]
    public void No_name_breaks_the_header_or_steers_the_fallback(string name)
    {
        string header = FileEndpoints.AttachmentDisposition(name);

        Assert.All(header, static c => Assert.InRange(c, ' ', '~'));
        Match match = Shape().Match(header);
        Assert.True(match.Success, header);
        Assert.DoesNotMatch(@"[""\\%/:;*?<>|]", match.Groups["fallback"].Value);
        string expected = new System.Text.UTF8Encoding(false, false).GetString(new System.Text.UTF8Encoding(false, false).GetBytes(name));
        Assert.Equal(
            string.Concat(expected.EnumerateRunes().Select(static r =>
                Rune.GetUnicodeCategory(r) == System.Globalization.UnicodeCategory.Format ? "_" : r.ToString())),
            Uri.UnescapeDataString(match.Groups["extended"].Value));
    }

    [Fact]
    public void A_format_character_never_reaches_the_extended_name()
    {
        // m4-files-integration B3: a direction override would let a saved name show one extension and carry another.
        Assert.Equal(
            "attachment; filename=\"rapor_gnp.exe\"; filename*=UTF-8''rapor_gnp.exe",
            FileEndpoints.AttachmentDisposition("rapor‮gnp.exe"));
        Assert.EndsWith("filename*=UTF-8''a_b_c.txt", FileEndpoints.AttachmentDisposition("a‍b⁦c.txt"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_plain_name_is_itself_in_both_parts_and_a_name_with_nothing_kept_falls_back()
    {
        Assert.Equal("attachment; filename=\"report-1.pdf\"; filename*=UTF-8''report-1.pdf", FileEndpoints.AttachmentDisposition("report-1.pdf"));
        Assert.Equal("attachment; filename=\"file\"; filename*=UTF-8''%D0%B4%D0%BE%D0%BC", FileEndpoints.AttachmentDisposition("дом"));
    }

    [GeneratedRegex("""^attachment; filename="(?<fallback>[^"]+)"; filename\*=UTF-8''(?<extended>[A-Za-z0-9!#$&+\-.^_`|~%]+)$""")]
    private static partial Regex Shape();
}
