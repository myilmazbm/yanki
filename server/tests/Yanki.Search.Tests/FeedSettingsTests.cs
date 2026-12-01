using Yanki.Core.Configuration;
using Yanki.Search.Feed;

namespace Yanki.Search.Tests;

/// <summary>The recheck read's margin (P20 (et)) against the margins it must sit between.</summary>
public sealed class FeedSettingsTests
{
    [Fact]
    public void The_default_recheck_margin_exceeds_the_allowed_clock_skew_and_stays_below_the_settle_margin()
    {
        var search = new SearchOptions();
        Assert.Null(SearchFeedSettings.RecheckMarginProblem(search.FeedRecheckMarginMs, search.FeedMarginMs, new ClusterOptions().MaxClockSkewMs));
        Assert.Equal(TimeSpan.FromMilliseconds(search.FeedRecheckMarginMs), SearchFeedSettings.From(search).RecheckMargin);

        Assert.NotNull(SearchFeedSettings.RecheckMarginProblem(500, 10_000, 500));
        Assert.NotNull(SearchFeedSettings.RecheckMarginProblem(10_000, 10_000, 500));
        Assert.Null(SearchFeedSettings.RecheckMarginProblem(0, 10_000, 500));
    }
}
