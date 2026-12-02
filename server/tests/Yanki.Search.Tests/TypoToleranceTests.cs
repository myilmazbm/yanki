using Lucene.Net.Index;
using Lucene.Net.Store;
using Yanki.Core.Search;
using Yanki.Search.Index;
using Yanki.Search.Query;

namespace Yanki.Search.Tests;

/// <summary>
/// Where the typo tolerance of the K9 box applies and what a result marks (P20 (hc) (2)): a term whose stem holds a
/// digit is an identifier and matches only exactly or by its stem; a typo alternative is marked only in a result that
/// was found through one.
/// </summary>
public sealed class TypoToleranceTests
{
    [Theory]
    [InlineData("4712", new[] { "471 tır", "4713 numaralı", "47120 sipariş" })]
    [InlineData("12345678", new[] { "12345687 kayıt", "1234567 kayıt", "123456789 kayıt" })] // two edits from length 8
    [InlineData("f5101", new[] { "f5102 hatası", "f510 hatası" })]
    [InlineData("v2beta", new[] { "v3beta sürümü", "v2bet sürümü" })]
    [InlineData("şube4712", new[] { "sube4713 kodu", "şube471 kodu" })] // a Turkish letter, folded, and a digit
    public async Task A_term_with_a_digit_finds_only_itself(string term, string[] near)
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        var at = new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);
        SearchDocument own = TestIndex.Doc(conversation, 1, $"{term} için plan lazım", at);
        await index.ApplyAsync([own, .. near.Select((body, i) => TestIndex.Doc(conversation, i + 2, body, at.AddMinutes(i + 1)))]);

        SearchIndexPage page = await index.SearchAsync(term, [TestIndex.Scope(conversation)]);
        SearchIndexPage missing = await index.SearchAsync(term + "5", [TestIndex.Scope(conversation)]);

        SearchHitRecord hit = Assert.Single(page.Hits);
        Assert.Equal(own.MessageId, hit.MessageId);
        Assert.Equal([term], hit.Highlights.Select(h => hit.Snippet[h.Start..h.End]));
        Assert.Empty(missing.Hits);
    }

    [Fact]
    public async Task A_mixed_query_keeps_tolerance_for_its_word_and_not_for_its_number()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        var at = new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);
        SearchDocument wanted = TestIndex.Doc(conversation, 1, "İstanbul 4712 sevkiyatı", at);
        SearchDocument otherNumber = TestIndex.Doc(conversation, 2, "İstanbul 471 tır", at.AddMinutes(1));
        SearchDocument nearNumber = TestIndex.Doc(conversation, 3, "İstanbul 4713 sevkiyatı", at.AddMinutes(2));
        await index.ApplyAsync([wanted, otherNumber, nearNumber]);

        SearchIndexPage page = await index.SearchAsync("istnbul 4712", [TestIndex.Scope(conversation)]);
        SearchIndexPage quoted = await index.SearchAsync("\"4712\" istnbul", [TestIndex.Scope(conversation)]);

        SearchHitRecord hit = Assert.Single(page.Hits);
        Assert.Equal(wanted.MessageId, hit.MessageId);
        Assert.Equal(["İstanbul", "4712"], hit.Highlights.Select(h => hit.Snippet[h.Start..h.End]));
        // A quoted term behaves as before: its exact form only, while the unquoted word stays tolerant.
        Assert.Equal([wanted.MessageId], quoted.Hits.Select(h => h.MessageId));
    }

    [Fact]
    public async Task Only_a_result_found_through_an_alternative_marks_it()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        var at = new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);
        SearchDocument exact = TestIndex.Doc(conversation, 1, "istanbul ofisi, istanbl yazılmış", at);
        SearchDocument typo = TestIndex.Doc(conversation, 2, "istanbl ofisi", at.AddMinutes(1));
        SearchDocument mixed = TestIndex.Doc(conversation, 3, "Ankara ve istanbul", at.AddMinutes(2));
        await index.ApplyAsync([exact, typo, mixed]);

        SearchIndexPage page = await index.SearchAsync("istanbul", [TestIndex.Scope(conversation)]);
        SearchIndexPage both = await index.SearchAsync("ankara istnbul", [TestIndex.Scope(conversation)]);

        Dictionary<Guid, string[]> marks = page.Hits.ToDictionary(h => h.MessageId, h => h.Highlights.Select(r => h.Snippet[r.Start..r.End]).ToArray());
        Assert.Equal(["istanbul"], marks[exact.MessageId]);
        Assert.Equal(["istanbl"], marks[typo.MessageId]);
        // One term matched exactly and the other only through an alternative: the result is of the typo class and
        // keeps the alternative's mark.
        SearchHitRecord hit = Assert.Single(both.Hits);
        Assert.Equal(mixed.MessageId, hit.MessageId);
        Assert.Equal(["Ankara", "istanbul"], hit.Highlights.Select(h => hit.Snippet[h.Start..h.End]));
    }

    /// <summary>
    /// P20 (he) (1): the limit of <see cref="QueryPolicy.TypoMaxTerms"/> (eight) counts every clause of the text query,
    /// short, digit and quoted ones too, a word written twice twice, a quoted phrase once; over it no term expands. A
    /// typo cursor an older build gave such a query continues with the strict results after it, none repeated. Each
    /// query ends with the one typo, "istanbl".
    /// </summary>
    [Theory]
    [InlineData("\"masa\" su 4712 ön-ek kalem defter kitap", 8, true)]
    [InlineData("\"masa\" su 4712 ön-ek kalem defter kitap lamba", 9, false)]
    [InlineData("su ön at el su ön at el", 9, false)] // mostly short, every word written twice
    [InlineData("\"kırmızı kalem defter\" kitap lamba perde dolap sandalye bardak", 8, true)] // ten words, eight terms
    public async Task A_query_of_more_than_eight_terms_gets_no_tolerance(string strict, int terms, bool tolerant)
    {
        Assert.Equal(8, QueryPolicy.Default.TypoMaxTerms);
        string query = $"{strict} istanbl";
        const string Body = "kırmızı kalem defter kitap lamba perde dolap sandalye bardak su ön at el 4712 masa ön-ek";
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        var day = new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);
        SearchDocument newest = TestIndex.Doc(conversation, 1, $"{Body} istanbl", day);
        SearchDocument typo = TestIndex.Doc(conversation, 2, $"{Body} istanbul", day.AddDays(-1));
        SearchDocument oldest = TestIndex.Doc(conversation, 3, $"{Body} istanbl", day.AddDays(-2));
        await index.ApplyAsync([newest, typo, oldest]);
        SearchScope[] scopes = [TestIndex.Scope(conversation)];

        SearchIndexPage first = await index.SearchAsync(query, scopes);
        (long high, long low) = IndexFields.Split(newest.MessageId);
        var request = new SearchIndexQuery(query, scopes, [], null, null, 50, ReadOnlyMemory<byte>.Empty);
        byte[] oldCursor = new SearchCursor(new ResultKey(day.Ticks, MatchClass.Exact, high, low), Typo: true).Encode(request);
        SearchIndexPage next = await index.SearchAsync(query, scopes, cursor: oldCursor);

        Guid[] expected = tolerant ? [newest.MessageId, typo.MessageId, oldest.MessageId] : [newest.MessageId, oldest.MessageId];
        Assert.Equal(expected, first.Hits.Select(h => h.MessageId));
        Assert.Equal(expected[1..], next.Hits.Select(h => h.MessageId));
        Assert.True(next.NextCursor.IsEmpty);
        bool marked = first.Hits.Concat(next.Hits).Any(h => h.Highlights.Any(r => h.Snippet[r.Start..r.End] == "istanbul"));
        Assert.Equal(tolerant, marked);

        // The term dictionary is not walked at all over the limit.
        await index.Handle.CommitAsync(new SearchFeedPosition(null, 1), CancellationToken.None);
        using DirectoryReader reader = DirectoryReader.Open(FSDirectory.Open(index.Path));
        Assert.Equal(SearchIndexStatus.Ok, CompiledQuery.TryCompile(request, out CompiledQuery? compiled));
        Assert.Equal(terms, compiled!.Text.Clauses.Count);
        var work = new QueryWork(CancellationToken.None);
        IReadOnlyList<string>[] alternatives = TypoExpansion.Expand(reader, compiled, QueryPolicy.Default, work);
        Assert.Equal(tolerant, work.Seeks > 0);
        Assert.Equal(tolerant, alternatives.Any(a => a.Count > 0));
    }
}
