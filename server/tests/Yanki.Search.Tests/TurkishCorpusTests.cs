using Yanki.Core.Search;
using Yanki.Search.Query;

namespace Yanki.Search.Tests;

/// <summary>
/// The analyzer chain against a small Turkish and English corpus with expected hits (K9: Turkish letters typed or not,
/// dotted and dotless i, suffixes; docs/m3-plan.md §4 "Türkçe ilgi derlemi"). Typo tolerance is off here so every hit
/// comes from folding and stemming; it has its own test.
/// </summary>
public sealed class TurkishCorpusTests
{
    private static readonly (string Label, string Body)[] Corpus =
    [
        ("m1", "Görüşme notlarını yarın paylaşacağım"),
        ("m2", "gorusme saat kacta?"),
        ("m3", "İSTANBUL ofisindeki toplantı iptal"),
        ("m4", "Istanbul'da yağmur var"),
        ("m5", "Toplantıda konuşuruz"),
        ("m6", "toplantılar çok uzun sürüyor"),
        ("m7", "Kitabı masaya bıraktım"),
        ("m8", "Yeni bir kitap aldım"),
        ("m9", "Raporu gönderdim"),
        ("m10", "raporlar hazır mı?"),
        ("m11", "IŞIK kapalı kalsın"),
        ("m12", "The meetings are moved to Friday"),
        ("m13", "Please review the release notes"),
        ("m14", "proje toplantısı yarın"),
        ("m15", "toplantısı proje hakkında değil"),
        ("m16", "Ankara'ya gidiyorum"),
        ("m17", "araba servise gitti"),
        ("m18", "Dersler pazartesi başlıyor"),
        ("m19", "vardiya listesi hazır"),
        ("m20", "krediler onaylandı"),
        ("m21", "bildirimler kapalı"),
    ];

    public static TheoryData<string, string[]> Queries => new()
    {
        { "görüşme", ["m1", "m2"] },
        { "gorusme", ["m1", "m2"] },
        { "GÖRÜŞME", ["m1", "m2"] },
        { "istanbul", ["m3", "m4"] },
        { "İstanbul", ["m3", "m4"] },
        { "ISTANBUL", ["m3", "m4"] },
        { "ışık", ["m11"] },
        { "isik", ["m11"] },
        { "toplantı", ["m3", "m5", "m6", "m14", "m15"] },
        { "toplantıda", ["m3", "m5", "m6", "m14", "m15"] },
        { "toplanti", ["m3", "m5", "m6", "m14", "m15"] },
        { "kitap", ["m7", "m8"] },
        { "kitabı", ["m7", "m8"] },
        { "rapor", ["m9", "m10"] },
        { "gönderiyorum", ["m9"] },
        { "ders", ["m18"] },
        { "meeting", ["m12"] },
        { "releases", ["m13"] },
        { "ankara", ["m16"] },
        { "araba", ["m17"] },
        { "ara", [] },
        { "\"proje toplantısı\"", ["m14"] },
        { "proje toplantı", ["m14", "m15"] },
        { "toplantı istanbul", ["m3"] },
        { "\"toplantı\"", ["m3"] }, // K9 box: a quoted single word matches its exact (folded) form only
        { "\"toplanti\"", ["m3"] },
        { "!!!", [] },
        // P20 (dt), (ej): a word is not stripped down to a shorter, unrelated one ("vardiya" is not "var").
        { "vardiya", ["m19"] },
        { "var", ["m4"] },
        { "kredi", ["m20"] },
        { "bildirim", ["m21"] },
        { "bil", [] },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public async Task Query_finds_what_a_Turkish_speaker_expects(string text, string[] expected)
    {
        await using TestIndex index = await TestIndex.OpenAsync(QueryPolicy.Default with { TypoEnabled = false });
        (Guid conversation, Dictionary<Guid, string> labels) = await SeedAsync(index);

        SearchIndexPage page = await index.SearchAsync(text, [TestIndex.Scope(conversation)]);

        Assert.Equal(SearchIndexStatus.Ok, page.Status);
        Assert.Equal(expected.Order(StringComparer.Ordinal), page.Hits.Select(h => labels[h.MessageId]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Exact_matches_come_first_within_a_day_and_newer_days_first()
    {
        await using TestIndex index = await TestIndex.OpenAsync(QueryPolicy.Default with { TypoEnabled = false });
        Guid conversation = Guid.NewGuid();
        var day = new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc);
        SearchDocument olderExact = TestIndex.Doc(conversation, 1, "toplantı saat ikide", day.AddHours(9));
        SearchDocument newerStemmed = TestIndex.Doc(conversation, 2, "toplantıda görüşürüz", day.AddHours(15));
        SearchDocument nextDayStemmed = TestIndex.Doc(conversation, 3, "toplantılar bitti", day.AddDays(1).AddHours(8));
        await index.ApplyAsync([olderExact, newerStemmed, nextDayStemmed]);

        SearchIndexPage page = await index.SearchAsync("toplantı", [TestIndex.Scope(conversation)]);

        Assert.Equal([nextDayStemmed.MessageId, olderExact.MessageId, newerStemmed.MessageId], page.Hits.Select(h => h.MessageId));
    }

    [Fact]
    public async Task Typo_tolerance_answers_only_when_results_are_few()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        (Guid conversation, Dictionary<Guid, string> labels) = await SeedAsync(index);

        SearchIndexPage typo = await index.SearchAsync("istnbul", [TestIndex.Scope(conversation)]);
        SearchIndexPage exact = await index.SearchAsync("istanbul", [TestIndex.Scope(conversation)], limit: 1);
        SearchIndexPage quoted = await index.SearchAsync("\"istnbul\"", [TestIndex.Scope(conversation)]);

        Assert.Equal(["m3", "m4"], typo.Hits.Select(h => labels[h.MessageId]).Order(StringComparer.Ordinal));
        // A quoted word asks for that word: never typo-expanded, even when it is a single token.
        Assert.Empty(quoted.Hits);
        // A full first page is not retried: the strict list continues through its cursor.
        Assert.Single(exact.Hits);
        Assert.False(exact.NextCursor.IsEmpty);
    }

    [Fact]
    public async Task Snippet_highlights_the_matching_words_in_the_raw_body()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        string body = new string('x', 300) + " Görüşme notları İstanbul'da";
        await index.ApplyAsync([TestIndex.Doc(conversation, 1, body, DateTime.UtcNow)]);

        SearchIndexPage page = await index.SearchAsync("gorusme istanbul", [TestIndex.Scope(conversation)]);

        SearchHitRecord hit = Assert.Single(page.Hits);
        Assert.True(hit.Snippet.Length <= 200);
        Assert.Equal(["Görüşme", "İstanbul'da"], hit.Highlights.Select(h => hit.Snippet[h.Start..h.End]));
    }

    private static async Task<(Guid Conversation, Dictionary<Guid, string> Labels)> SeedAsync(TestIndex index)
    {
        Guid conversation = Guid.NewGuid();
        var labels = new Dictionary<Guid, string>();
        var documents = new List<SearchDocument>();
        var start = new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < Corpus.Length; i++)
        {
            SearchDocument document = TestIndex.Doc(conversation, i + 1, Corpus[i].Body, start.AddHours(i));
            labels[document.MessageId] = Corpus[i].Label;
            documents.Add(document);
        }

        await index.ApplyAsync(documents);
        return (conversation, labels);
    }
}
