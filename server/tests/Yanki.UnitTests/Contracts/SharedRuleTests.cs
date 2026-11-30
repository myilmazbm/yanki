using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Search;

namespace Yanki.UnitTests.Contracts;

/// <summary>
/// Two rules with one home in Core that two wave-1 packages apply on either side of a seam (m3-contracts-seams fix
/// round): the query text rule (P10: the api node and the index) and the fit bound of edits and reactions (the use case
/// and the write batch). A change to either moves both sides at once; these cases pin the protocol's sentences.
/// </summary>
public sealed class SharedRuleTests
{
    [Theory]
    [InlineData("merhaba", 1, 1)]
    [InlineData("  görüşme   notları ", 2, 2)]
    [InlineData("a \"b c\" d", 3, 4)]
    [InlineData("\"açık öbek", 1, 2)]
    [InlineData("foo-bar from:ali", 2, 2)]
    [InlineData("a b　c", 3, 3)]
    [InlineData("x \"\" y", 2, 2)]
    public void Query_text_counts_terms_by_the_protocol(string text, int clauses, int terms)
    {
        Assert.Equal(SearchQueryTextStatus.Ok, SearchQueryText.TryParse(text, out ParsedSearchText? parsed));
        Assert.NotNull(parsed);
        Assert.Equal(clauses, parsed.Clauses.Count);
        Assert.Equal(terms, parsed.TermCount);
    }

    [Fact]
    public void Query_text_bounds_and_empty_forms()
    {
        Assert.Equal(SearchQueryTextStatus.Empty, SearchQueryText.TryParse(null, out _));
        Assert.Equal(SearchQueryTextStatus.Empty, SearchQueryText.TryParse(" \"  \" ", out _));
        Assert.Equal(SearchQueryTextStatus.Ok, SearchQueryText.TryParse(string.Join(' ', Enumerable.Repeat("t", 16)), out _));
        Assert.Equal(SearchQueryTextStatus.TooManyTerms, SearchQueryText.TryParse(string.Join(' ', Enumerable.Repeat("t", 17)), out _));
        Assert.Equal(SearchQueryTextStatus.Ok, SearchQueryText.TryParse("  " + new string('a', 256) + "  ", out _));
        Assert.Equal(SearchQueryTextStatus.TooLong, SearchQueryText.TryParse(new string('a', 257), out _));
    }

    [Fact]
    public void Phrase_terms_keep_their_order()
    {
        Assert.Equal(SearchQueryTextStatus.Ok, SearchQueryText.TryParse("önce \"iki üç\"", out ParsedSearchText? parsed));
        Assert.NotNull(parsed);
        Assert.False(parsed.Clauses[0].IsPhrase);
        Assert.True(parsed.Clauses[1].IsPhrase);
        Assert.Equal(["iki", "üç"], parsed.Clauses[1].Terms);
    }

    [Fact]
    public void The_fit_bound_leaves_room_for_the_largest_m2_message_at_the_defaults()
    {
        var chat = new ChatOptions();
        int bound = MessageStateSize.MaxTextUnits(65_536, chat.MaxMentionsPerMessage, chat.MaxReactionsPerMessage);

        // A body at its limit and metadata at its byte limit (one UTF-16 unit per byte at most) are never refused.
        Assert.True(bound >= chat.MaxBodyLength + chat.MaxMetadataBytes, $"bound {bound}");
        Assert.Equal(0, MessageStateSize.MaxTextUnits(1_024, 20, 20));
    }
}
