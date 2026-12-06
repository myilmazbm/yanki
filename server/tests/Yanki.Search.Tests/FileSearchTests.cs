using System.Globalization;
using Xunit.Abstractions;
using Yanki.Core.Search;
using Yanki.Search.Analysis;

namespace Yanki.Search.Tests;

/// <summary>
/// M4 (m4-search-files; docs/m4-plan.md T15): a file message is found by its attachments' names (each word and the
/// extension), never by a phrase running from the caption into a name or from one name into the next; <c>has=file</c>
/// narrows every kind of query and binds the cursor; a hit carries its files with the ranges of each name that matched.
/// </summary>
public sealed class FileSearchTests(ITestOutputHelper output)
{
    private static readonly DateTime At = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_name_is_cut_at_every_character_the_tokenizer_keeps_inside_a_word()
    {
        var joiners = new List<char>();
        for (int code = 0; code <= 0xFFFF; code++)
        {
            char c = (char)code;
            if (char.IsSurrogate(c) || IsWordCharacter(c))
            {
                continue;
            }

            // Latin letters, digits, both mixes, Hebrew letters (" joins them) and katakana.
            foreach (string template in (string[])["ab{0}cd", "12{0}34", "ab{0}12", "12{0}ab", "אב{0}גד", "アイ{0}ウエ"])
            {
                string text = string.Format(CultureInfo.InvariantCulture, template, c);
                if (TextAnalysis.Tokens(text).Count != 1)
                {
                    continue;
                }

                // The tokenizer keeps the character inside a word: in a name it separates.
                joiners.Add(c);
                Assert.Equal(2, TextAnalysis.Tokens(TextAnalysis.NameWords(text)).Count);
            }
        }

        output.WriteLine("joiners: " + string.Join(" ", joiners.Distinct().Select(c => $"U+{(int)c:X4}")));

        // The runs of a name's forms (NameForms) are joined by exactly these characters.
        Assert.Equal(NameForms.JoinerCharacters.Order(), joiners.Distinct().Order());

        // What the word-break rules are known for (and what file names use).
        Assert.Contains('_', joiners);
        Assert.Contains('.', joiners);
        Assert.Contains('\'', joiners);
        Assert.Contains(',', joiners);
        Assert.Equal(["rapor", "2024", "final", "xlsx"], TextAnalysis.Tokens(TextAnalysis.NameWords("rapor_2024.final.xlsx")).Select(t => t.Text));
        Assert.Equal(["rapor_2024", "final.xlsx"], TextAnalysis.Tokens("rapor_2024.final.xlsx").Select(t => t.Text));
    }

    [Fact]
    public async Task A_file_message_without_a_caption_is_found_by_each_word_of_its_name_and_the_hit_carries_its_files()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        SearchScope[] scopes = [TestIndex.Scope(conversation)];
        SearchDocument file = FileDoc(conversation, 1, string.Empty, At, ("rapor_2024.final.xlsx", 5_000), ("Görüşme NOTLARI.pdf", 7));
        SearchDocument text = TestIndex.Doc(conversation, 2, "final xlsx", At.AddMinutes(1));
        await index.ApplyAsync([file, text]);

        foreach (string word in (string[])["rapor", "2024", "final", "xlsx", "gorusme", "GÖRÜŞME", "notları", "pdf", "\"rapor 2024\""])
        {
            SearchIndexPage page = await index.SearchAsync(word, scopes, hasFile: true);
            Assert.Equal(file.MessageId, Assert.Single(page.Hits).MessageId);
        }

        SearchHitRecord hit = Assert.Single((await index.SearchAsync("final", scopes, hasFile: true)).Hits);
        Assert.Equal(string.Empty, hit.Snippet);
        Assert.Empty(hit.Highlights);
        Assert.Collection(
            hit.Attachments!,
            a =>
            {
                Assert.Equal(("rapor_2024.final.xlsx", "application/octet-stream", 5_000L), (a.Name, a.MediaType, a.Size));
                Assert.Equal([new SearchHighlight(11, 16)], a.Highlights!);
            },
            a => Assert.Empty(a.Highlights!));

        SearchHitRecord turkish = Assert.Single((await index.SearchAsync("görüşme notlari", scopes, hasFile: true)).Hits);
        Assert.Equal([new SearchHighlight(0, 7), new SearchHighlight(8, 15)], turkish.Attachments![1].Highlights!);

        // Both match "final xlsx"; the text message's hit carries no attachments.
        SearchIndexPage both = await index.SearchAsync("final xlsx", scopes);
        Assert.Equal([text.MessageId, file.MessageId], both.Hits.Select(h => h.MessageId));
        Assert.Null(both.Hits[0].Attachments);
    }

    [Fact]
    public async Task No_phrase_runs_from_the_caption_into_a_name_or_from_one_name_into_the_next()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        SearchScope[] scopes = [TestIndex.Scope(conversation)];
        SearchDocument file = FileDoc(conversation, 1, "aylik", At, ("rapor.pdf", 1), ("butce.xlsx", 1));
        await index.ApplyAsync([file]);

        Assert.Single((await index.SearchAsync("aylik rapor butce", scopes)).Hits);
        Assert.Single((await index.SearchAsync("\"rapor pdf\"", scopes)).Hits);
        Assert.Empty((await index.SearchAsync("\"aylik rapor\"", scopes)).Hits);
        Assert.Empty((await index.SearchAsync("\"pdf butce\"", scopes)).Hits);
    }

    [Fact]
    public async Task A_name_is_found_by_the_strings_a_person_types_and_by_nothing_else()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        SearchScope[] scopes = [TestIndex.Scope(conversation)];
        SearchDocument file = FileDoc(conversation, 1, string.Empty, At, ("rapor_2024.final.xlsx", 1), ("rapor.pdf", 1));
        SearchDocument prefixed = FileDoc(conversation, 2, string.Empty, At.AddMinutes(1), ("proje_rapor.pdf", 1));
        SearchDocument form = FileDoc(conversation, 3, string.Empty, At.AddMinutes(2), ("ik_izin_formu.docx", 1));
        SearchDocument captioned = FileDoc(conversation, 4, "aylik", At.AddMinutes(3), ("ozet.pdf", 1), ("butce.xlsx", 1));
        await index.ApplyAsync([file, prefixed, form, captioned]);

        // A query is not cut: each of these is one token (or a phrase of tokens) of one form of a name.
        (string Query, SearchDocument[] Found)[] cases =
        [
            ("rapor_2024.final.xlsx", [file]), ("final.xlsx", [file]), ("rapor_2024", [file]),
            ("rapor_2024.final", [file]), ("2024.final.xlsx", [file]),
            ("proje_rapor", [prefixed]), ("proje_rapor.pdf", [prefixed]), ("rapor.pdf", [prefixed, file]),
            ("ik_izin_formu", [form]), ("izin_formu", [form]), ("izin_formu.docx", [form]), ("formu.docx", [form]), ("ik_izin", [form]),
        ];
        foreach ((string query, SearchDocument[] found) in cases)
        {
            Assert.Equal(found.Select(d => d.MessageId), (await index.SearchAsync(query, scopes)).Hits.Select(h => h.MessageId));
        }

        // No form and no word sequence of a name: nothing (a part of a word is the typo tolerance's, as anywhere).
        foreach (string query in (string[])["izin.docx", "rapor_final", "proje.pdf", "\"ik formu\""])
        {
            Assert.Empty((await index.SearchAsync(query, scopes)).Hits);
        }

        // No phrase runs from one form into the next, from a name into the next, or from the caption into a name.
        foreach (string query in (string[])["\"pdf rapor.pdf\"", "\"proje_rapor rapor.pdf\"", "\"ik_izin izin_formu\"", "\"final.xlsx rapor\"", "\"ozet.pdf butce\"", "\"aylik ozet.pdf\"", "\"aylik ozet\""])
        {
            Assert.Empty((await index.SearchAsync(query, scopes)).Hits);
        }

        // Highlights: a match of a new form, and a query that matches several forms, merged into ascending ranges.
        SearchHitRecord stem = Assert.Single((await index.SearchAsync("proje_rapor", scopes)).Hits);
        Assert.Equal([new SearchHighlight(0, 11)], stem.Attachments![0].Highlights!);
        SearchHitRecord based = (await index.SearchAsync("rapor.pdf", scopes)).Hits[0];
        Assert.Equal([new SearchHighlight(6, 15)], based.Attachments![0].Highlights!);
        SearchHitRecord ends = Assert.Single((await index.SearchAsync("ik_izin formu.docx", scopes)).Hits);
        Assert.Equal([new SearchHighlight(0, 7), new SearchHighlight(8, 18)], ends.Attachments![0].Highlights!);
        SearchHitRecord overlapping = Assert.Single((await index.SearchAsync("izin_formu ik_izin", scopes)).Hits);
        Assert.Equal([new SearchHighlight(0, 13)], overlapping.Attachments![0].Highlights!);
        SearchHitRecord both = Assert.Single((await index.SearchAsync("rapor rapor_2024 final final.xlsx", scopes)).Hits);
        Assert.Equal([new SearchHighlight(0, 10), new SearchHighlight(11, 21)], both.Attachments![0].Highlights!);
        Assert.Equal([new SearchHighlight(0, 5)], both.Attachments[1].Highlights!);
    }

    [Fact]
    public async Task The_limit_that_remains_is_the_one_the_protocol_states()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        SearchScope[] scopes = [TestIndex.Scope(conversation)];
        SearchDocument two = FileDoc(conversation, 1, string.Empty, At, ("ik_izin_formu ozet.pdf", 1));
        SearchDocument seven = FileDoc(conversation, 2, string.Empty, At.AddMinutes(1), ("a_b_c_d_e_f_g.txt", 1));
        Guid other = Guid.NewGuid(); // the bound's name has the forms of a_b_c_d_e_f: kept apart from the seven-part run
        SearchScope[] otherScopes = [TestIndex.Scope(other)];
        SearchDocument bound = FileDoc(other, 1, string.Empty, At.AddMinutes(2), ("a_b_c_d_e_f g_h_i_j_k_l.txt", 1));
        SearchDocument hyphen = FileDoc(conversation, 3, string.Empty, At.AddMinutes(3), ("ik_izin_formu-ozet.pdf", 1));
        await index.ApplyAsync([two, seven, bound, hyphen]);

        // A phrase from one joined run into the next: only where the tokens of the whole name, of the stem or of the cut
        // words stand adjacent. A term the analyzer splits (at a hyphen) is such a phrase.
        Assert.Empty((await index.SearchAsync("\"izin_formu ozet.pdf\"", scopes)).Hits);
        Assert.Equal([hyphen.MessageId, two.MessageId], (await index.SearchAsync("\"ik_izin_formu ozet.pdf\"", scopes)).Hits.Select(h => h.MessageId));
        Assert.Equal([hyphen.MessageId, two.MessageId], (await index.SearchAsync("\"ik_izin_formu ozet\"", scopes)).Hits.Select(h => h.MessageId));
        Assert.Equal([hyphen.MessageId, two.MessageId], (await index.SearchAsync("\"formu ozet\"", scopes)).Hits.Select(h => h.MessageId));
        Assert.Empty((await index.SearchAsync("izin_formu-ozet.pdf", scopes)).Hits);

        // The middle of a run longer than six parts, and forms beyond the bound, are not written.
        Assert.Empty((await index.SearchAsync("c_d", scopes)).Hits);
        Assert.Equal([seven.MessageId], (await index.SearchAsync("c_d_e_f_g.txt", scopes)).Hits.Select(h => h.MessageId));
        Assert.Empty((await index.SearchAsync("g_h", otherScopes)).Hits);
        Assert.Equal([bound.MessageId], (await index.SearchAsync("e_f", otherScopes)).Hits.Select(h => h.MessageId));
    }

    [Fact]
    public async Task Names_with_letters_outside_the_basic_plane_only_separators_or_a_hundred_units_are_indexed_and_marked_in_place()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        SearchScope[] scopes = [TestIndex.Scope(conversation)];
        string astral = "\U0001F600rapor\U0001F600final.pdf"; // emoji between the words: two UTF-16 units each
        string separators = "_.-_ ().";
        string hundred = new string('a', 96) + ".pdf";
        Assert.Equal(100, hundred.Length);
        SearchDocument first = FileDoc(conversation, 1, string.Empty, At, (astral, 1));
        SearchDocument second = FileDoc(conversation, 2, string.Empty, At.AddMinutes(1), (separators, 1));
        SearchDocument third = FileDoc(conversation, 3, string.Empty, At.AddMinutes(2), (hundred, 1));
        await index.ApplyAsync([first, second, third]);

        SearchHitRecord hit = Assert.Single((await index.SearchAsync("final", scopes)).Hits);
        SearchHighlight range = Assert.Single(hit.Attachments![0].Highlights!);
        Assert.Equal("final", astral[range.Start..range.End]);
        Assert.Equal(first.MessageId, Assert.Single((await index.SearchAsync("rapor", scopes)).Hits).MessageId);
        Assert.Equal(third.MessageId, Assert.Single((await index.SearchAsync(new string('a', 96), scopes)).Hits).MessageId);
        Assert.Equal([third.MessageId, first.MessageId], (await index.SearchAsync("pdf", scopes)).Hits.Select(h => h.MessageId));

        // A name of separators only has no word, and is still a file.
        Assert.Equal([third.MessageId, second.MessageId, first.MessageId], (await index.SearchAsync(string.Empty, scopes, hasFile: true)).Hits.Select(h => h.MessageId));
        Assert.Equal(separators, (await index.SearchAsync(string.Empty, scopes, hasFile: true)).Hits[1].Attachments![0].Name);
    }

    [Fact]
    public async Task Has_file_narrows_every_kind_of_query_and_binds_the_cursor()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        Guid alice = Guid.NewGuid();
        Guid bob = Guid.NewGuid();
        SearchScope[] scopes = [TestIndex.Scope(conversation)];
        var files = new List<SearchDocument>();
        var all = new List<SearchDocument>();
        for (int i = 0; i < 12; i++)
        {
            Guid sender = i % 2 == 0 ? alice : bob;
            SearchDocument document = i % 3 == 0
                ? FileDoc(conversation, i + 1, "plan " + i, At.AddHours(i), sender, ("ek" + i + ".pdf", i))
                : TestIndex.Doc(conversation, i + 1, "plan " + i, At.AddHours(i), sender);
            all.Add(document);
            if (i % 3 == 0)
            {
                files.Add(document);
            }
        }

        await index.ApplyAsync(all);
        Guid[] newestFirst = [.. files.OrderByDescending(f => f.CreatedAt).Select(f => f.MessageId)];

        Assert.Equal(newestFirst, (await index.SearchAsync(string.Empty, scopes, hasFile: true)).Hits.Select(h => h.MessageId));
        Assert.Equal(newestFirst, (await index.SearchAsync("plan", scopes, hasFile: true)).Hits.Select(h => h.MessageId));
        Assert.Equal(
            files.Where(f => f.SenderId == alice).OrderByDescending(f => f.CreatedAt).Select(f => f.MessageId),
            (await index.SearchAsync("plan", scopes, senders: [alice], hasFile: true)).Hits.Select(h => h.MessageId));
        Assert.Equal(
            [files[2].MessageId, files[1].MessageId],
            (await index.SearchAsync(string.Empty, scopes, after: At.AddHours(3), before: At.AddHours(7), hasFile: true)).Hits.Select(h => h.MessageId));
        Assert.Empty((await index.SearchAsync("\"plan 1\"", scopes, hasFile: true)).Hits);
        Assert.Equal(12, (await index.SearchAsync("plan", scopes)).Hits.Count);

        // A typo page keeps the filter.
        Assert.Equal(newestFirst, (await index.SearchAsync("plab", scopes, hasFile: true)).Hits.Select(h => h.MessageId));

        // Paging: every file once, in order; a cursor of the query without the filter is another query's.
        var query = new SearchIndexQuery("plan", scopes, [], null, null, 1, ReadOnlyMemory<byte>.Empty, HasFile: true);
        Assert.Equal(newestFirst, (await index.SearchAllAsync(query)).Select(h => h.MessageId));
        SearchIndexPage unfiltered = await index.SearchAsync("plan", scopes, limit: 2);
        Assert.Equal(SearchIndexStatus.InvalidCursor, (await index.SearchAsync("plan", scopes, limit: 2, cursor: unfiltered.NextCursor, hasFile: true)).Status);
        SearchIndexPage filtered = await index.SearchAsync("plan", scopes, limit: 2, hasFile: true);
        Assert.Equal(SearchIndexStatus.InvalidCursor, (await index.SearchAsync("plan", scopes, limit: 2, cursor: filtered.NextCursor)).Status);
    }

    [Fact]
    public async Task An_edit_keeps_the_names_a_deletion_removes_them_and_the_visibility_rule_hides_them()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        SearchScope[] scopes = [TestIndex.Scope(conversation)];
        SearchDocument file = FileDoc(conversation, 1, "eski aciklama", At, ("sozlesme.docx", 1));
        SearchDocument later = FileDoc(conversation, 2, string.Empty, At.AddMinutes(1), ("sozlesme_ek.docx", 1));
        await index.ApplyAsync([file, later]);

        // An edit of the caption (the feed reads the message again, with its attachments).
        await index.ApplyAsync([file with { Body = "yeni aciklama" }]);
        Assert.Empty((await index.SearchAsync("eski", scopes)).Hits);
        Assert.Single((await index.SearchAsync("yeni sozlesme", scopes)).Hits);

        // A member whose history starts at seq 2 never finds seq 1, by name or by the filter.
        SearchScope[] late = [TestIndex.Scope(conversation, visibleFromSeq: 2)];
        Assert.Equal([later.MessageId], (await index.SearchAsync("sozlesme", late)).Hits.Select(h => h.MessageId));
        Assert.Equal([later.MessageId], (await index.SearchAsync(string.Empty, late, hasFile: true)).Hits.Select(h => h.MessageId));

        await index.ApplyAsync([], file);
        Assert.Equal([later.MessageId], (await index.SearchAsync("sozlesme", scopes)).Hits.Select(h => h.MessageId));
        Assert.Equal([later.MessageId], (await index.SearchAsync(string.Empty, scopes, hasFile: true)).Hits.Select(h => h.MessageId));
    }

    private static bool IsWordCharacter(char c) =>
        char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark or UnicodeCategory.Format or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber
            or UnicodeCategory.OtherSymbol; // the circled letters U+24B6-U+24E9 are letters to the word-break rules

    private static SearchDocument FileDoc(Guid conversation, long seq, string caption, DateTime at, params (string Name, long Size)[] files) =>
        FileDoc(conversation, seq, caption, at, Guid.Empty, files);

    private static SearchDocument FileDoc(Guid conversation, long seq, string caption, DateTime at, Guid sender, params (string Name, long Size)[] files) =>
        TestIndex.Doc(conversation, seq, caption, at, sender) with
        {
            Attachments = [.. files.Select(f => new SearchAttachment(f.Name, "application/octet-stream", f.Size))],
        };
}
