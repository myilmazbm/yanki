using System.Text.Json;
using Yanki.WsLoad;

namespace Yanki.LoadTools.Tests;

/// <summary>
/// The search traffic's percentile rule (docs/m3-plan.md P20 (gs), decision 2): every request enters the percentiles
/// with its own elapsed time, whatever it answered; the answers that were not 200 stay counted by status beside them,
/// and the percentiles over the 200 answers alone stay under <c>only200</c>. A regression would hide slow failures in a
/// recorded run again.
/// </summary>
public sealed class SearchPercentileRuleTests
{
    [Fact]
    public void One_timed_out_request_moves_the_p99_of_every_row_it_belongs_to_and_not_the_200_only_p99()
    {
        // 50 requests: 49 answered 200 in 10..58 ms, one gave up after 2,000 ms (status 0). With 50 samples the p99 is
        // the slowest, so the timed-out request is the p99 under the rule and invisible to the 200-only percentiles.
        var steady = new List<SearchSample>();
        for (int i = 0; i < 49; i++)
        {
            steady.Add(new SearchSample(60 + i, "word", 1, 1, 15_000, 200, 10 + i, 20, true));
        }

        steady.Add(new SearchSample(120, "word", 1, 1, 15_000, 0, 2_000, 0, true));
        var options = new Options(
            new Uri("http://127.0.0.1:1/"), null, 20, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10), 0.1, 20, [], null,
            TimeSpan.FromMilliseconds(125), TimeSpan.FromSeconds(30), "rule");
        var report = new SearchRunReport(DateTime.UnixEpoch, options, [.. steady], [], [1, 2, 3, 4, 5, 6, 7, 8, 9], 0, 0, 0, 0, 0);

        using JsonDocument json = JsonDocument.Parse(report.ToJson());
        JsonElement[] rows =
        [
            json.RootElement.GetProperty("all"),
            json.RootElement.GetProperty("byQuery").GetProperty("word"),
            json.RootElement.GetProperty("heavy10kTo20k"),
        ];
        foreach (JsonElement row in rows)
        {
            Assert.Equal(50, row.GetProperty("requests").GetInt32());
            Assert.Equal(49, row.GetProperty("ok").GetInt32());
            Assert.Equal(1, row.GetProperty("failed").GetInt32());
            Assert.Equal(1, row.GetProperty("statuses").GetProperty("0").GetInt32());
            Assert.Equal(2_000, row.GetProperty("p99Ms").GetDouble());
            Assert.Equal(2_000, row.GetProperty("maxMs").GetDouble());
            Assert.Equal(58, row.GetProperty("only200").GetProperty("p99Ms").GetDouble());
            Assert.Equal(58, row.GetProperty("only200").GetProperty("maxMs").GetDouble());
        }

        Assert.Contains("p99 2000.0 ms", report.Summary(), StringComparison.Ordinal);
        Assert.Contains("200 only p99 58.0 ms", report.Summary(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_decile_row_counts_a_503_with_its_time()
    {
        // Ordinary users (memberships below 10,000) fall into the decile rows; a 503 after the node's 2 s timeout is
        // the slowest request of its decile.
        var steady = new List<SearchSample>();
        for (int i = 0; i < 9; i++)
        {
            steady.Add(new SearchSample(60 + i, "word", 1, 2, 5, 200, 20, 20, true));
        }

        steady.Add(new SearchSample(70, "word", 1, 2, 5, 503, 2_010, 0, true));
        var options = new Options(
            new Uri("http://127.0.0.1:1/"), null, 20, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10), 0.1, 20, [], null,
            TimeSpan.FromMilliseconds(125), TimeSpan.FromSeconds(30), "rule");
        var report = new SearchRunReport(DateTime.UnixEpoch, options, [.. steady], [], [10, 20, 30, 40, 50, 60, 70, 80, 90], 0, 0, 0, 0, 0);

        using JsonDocument json = JsonDocument.Parse(report.ToJson());
        JsonElement d1 = json.RootElement.GetProperty("byMembershipDecile").GetProperty("d1");
        Assert.Equal(10, d1.GetProperty("requests").GetInt32());
        Assert.Equal(1, d1.GetProperty("statuses").GetProperty("503").GetInt32());
        Assert.Equal(2_010, d1.GetProperty("p99Ms").GetDouble());
        Assert.Equal(20, d1.GetProperty("only200").GetProperty("p99Ms").GetDouble());
        Assert.Equal(20, d1.GetProperty("p50Ms").GetDouble());
    }
}
