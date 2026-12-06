using Xunit.Abstractions;
using Yanki.Search.Analysis;

namespace Yanki.Search.Tests;

/// <summary>
/// M4 (m4-search-files): the forms of a file name the index holds (<see cref="NameForms"/>): the cut words, the whole
/// name, the name without its extension, the forms of each joined run; the two skip rules, the bound and the order.
/// </summary>
public sealed class NameFormsTests(ITestOutputHelper output)
{
    [Fact]
    public void A_name_the_tokenizer_keeps_as_one_token_gives_its_stem_and_its_base_name_with_the_extension()
    {
        List<NameForm> forms = NameForms.Of("proje_rapor.pdf");

        Assert.Equal(["proje rapor pdf", "proje_rapor.pdf", "proje_rapor", "rapor.pdf"], forms.Select(f => f.Text));
        Assert.Equal([0, 0, 0, 6], forms.Select(f => f.Start));
        Assert.Equal([new AnalyzedToken("rapor.pdf", 6, 15)], forms[3].Tokens);
    }

    [Fact]
    public void A_name_split_at_a_digit_gives_the_forms_a_query_would_be_and_skips_one_that_adds_nothing()
    {
        // The whole name is [rapor_2024, final.xlsx]; "2024.final" analyzes as [2024, final], the cut words: not written.
        List<NameForm> forms = NameForms.Of("rapor_2024.final.xlsx");

        Assert.Equal(
            ["rapor 2024 final xlsx", "rapor_2024.final.xlsx", "rapor_2024.final", "rapor_2024", "2024.final.xlsx", "final.xlsx"],
            forms.Select(f => f.Text));
        Assert.Equal([new AnalyzedToken("2024", 6, 10), new AnalyzedToken("final.xlsx", 11, 21)], forms[4].Tokens);
    }

    [Fact]
    public void Spaces_and_a_hyphen_end_a_run_and_a_name_whose_forms_add_nothing_is_its_cut_words_alone()
    {
        Assert.Equal(
            ["Proje Raporu son hali pdf", "Proje-Raporu son_hali.pdf", "Proje-Raporu son_hali", "son_hali", "son_hali.pdf", "hali.pdf"],
            NameForms.Of("Proje-Raporu son_hali.pdf").Select(f => f.Text));

        // Every form of this name analyzes as its cut words: neither the whole name nor the name without ".pdf" is written.
        Assert.Equal(["Proje Raporu  son  pdf"], NameForms.Of("Proje Raporu (son).pdf").Select(f => f.Text));
    }

    [Fact]
    public void A_run_longer_than_six_parts_gives_only_the_forms_at_its_ends()
    {
        List<NameForm> forms = NameForms.Of("a_b_c_d_e_f_g.txt");

        Assert.Equal(
            [
                "a b c d e f g txt", "a_b_c_d_e_f_g.txt", "a_b_c_d_e_f_g",
                "a_b", "a_b_c", "a_b_c_d", "a_b_c_d_e", "a_b_c_d_e_f",
                "b_c_d_e_f_g.txt", "c_d_e_f_g.txt", "d_e_f_g.txt", "e_f_g.txt", "f_g.txt", "g.txt",
            ],
            forms.Select(f => f.Text));
    }

    [Fact]
    public void A_name_that_reaches_the_bound_keeps_the_first_sixteen_forms_in_order()
    {
        // The name without its extension, then the first run's fifteen forms; the second run gets none.
        List<NameForm> forms = NameForms.Of("a_b_c_d_e_f g_h_i_j_k_l.txt");

        Assert.Equal(2 + NameForms.MaxExtraForms, forms.Count);
        Assert.Equal("a_b_c_d_e_f g_h_i_j_k_l", forms[2].Text);
        Assert.Equal(["a_b", "a_b_c"], forms.Skip(3).Take(2).Select(f => f.Text));
        Assert.Equal("e_f", forms[^1].Text);
        Assert.DoesNotContain(forms, f => f.Text == "g_h");

        // A value holds at most one token per unit, so a name of 100 units costs at most 18 x 100 tokens. Kana and
        // ideographs are a token each without a separator: 70 of them, then a run of 14 parts whose every suffix is
        // written, come close (the cut value alone holds 85 tokens).
        string costly = new string('あ', 70) + "a" + string.Concat(Enumerable.Repeat("_b", 13)) + ".x";
        List<NameForm> costlyForms = NameForms.Of(costly);
        int tokens = costlyForms.Sum(f => f.Tokens.Count);
        output.WriteLine($"costly name of {costly.Length} units: {costlyForms.Count} values, {tokens} tokens");
        Assert.Equal(2 + NameForms.MaxExtraForms, costlyForms.Count);
        Assert.Equal(1_082, tokens);
    }

    [Fact]
    public void The_chain_runs_for_a_form_only_when_it_may_add_something_and_never_more_than_the_cap()
    {
        // Latin letters that a comma never joins: no form is tried, the chain runs for the cut words and the whole name.
        string letters = string.Join(",", Enumerable.Repeat("a", 50));
        Assert.Single(NameForms.Of(letters, out int analyses));
        Assert.Equal(2, analyses);

        // Kana are tried (the tokenizer's longest match makes their gaps depend on where a token began); none adds
        // anything, and the chain stops at the cap.
        string kana = string.Join(",", Enumerable.Repeat("あ", 50));
        Assert.Single(NameForms.Of(kana, out analyses));
        Assert.Equal(NameForms.MaxAnalyses, analyses);
    }

    [Fact]
    public void Turkish_letters_and_the_typographic_apostrophe_are_folded_and_joined_as_in_a_query()
    {
        List<NameForm> forms = NameForms.Of("Ali’nin Görüşme_Notları.docx");

        Assert.Equal(
            [
                "Ali nin Görüşme Notları docx", "Ali’nin Görüşme_Notları.docx", "Ali’nin Görüşme_Notları", "Ali’nin",
                "Görüşme_Notları", "Görüşme_Notları.docx", "Notları.docx",
            ],
            forms.Select(f => f.Text));
        Assert.Equal([new AnalyzedToken("ali'nin", 0, 7), new AnalyzedToken("gorusme_notlari", 8, 23)], forms[2].Tokens);
        Assert.Equal(TextAnalysis.Tokens("ALİ’NİN").Select(t => t.Text), forms[3].Tokens.Select(t => t.Text));
    }
}
