using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Threading.Channels;
using Xunit.Abstractions;
using Yanki.Core.Data;
using Yanki.Core.Ids;
using Yanki.Core.Search;
using Yanki.Data;
using Yanki.Data.Chat;
using Yanki.Data.Search;
using Yanki.IntegrationTests.Data;
using Yanki.Search.Feed;
using Yanki.Search.Rebuild;

namespace Yanki.IntegrationTests.Search;

/// <summary>
/// How many new messages commit out of id order, so that the eager read passes them and only a later read applies them
/// (docs/m3-plan.md P20 (et)): the product's send path (<see cref="SqlChatMessageWriter.AppendAsync"/>: the id is made
/// before the batch, the seq and the insert commit under the conversation lock) driven by many concurrent senders with
/// Poisson arrivals, against the product's feed with its default margin and poll interval. Counted: rows the eager read
/// applied, rows the recheck read added, rows the settle read added, and the delay from a send's return to the row's
/// first apply. A run with two id sources whose clocks differ stands for two api nodes. A measurement, not a check
/// (<c>YANKI_SEARCH_MEASURE=1</c>); the machine is shared, the numbers are diagnostic.
/// </summary>
public sealed class SearchFeedOrderMeasurement(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private const int Users = 400;
    private const int Conversations = 300;
    private const int Members = 6;
    private const int Senders = 32;
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Margin = TimeSpan.FromMilliseconds(10_000);

    [SearchMeasurementFact]
    public async Task Rows_committed_out_of_id_order_and_their_delay()
    {
        CancellationToken ct = CancellationToken.None;
        Guid[] users = await fixture.CreateUsersAsync(Users, "order-", ct);
        var random = new Random(20261201);
        var conversations = new (Guid Id, Guid[] Members)[Conversations];
        IConversationWriter groups = fixture.Resolve<IConversationWriter>();
        for (int i = 0; i < Conversations; i++)
        {
            Guid[] members = [.. users.OrderBy(_ => random.Next()).Take(Members)];
            GroupCreateResult group = await groups.CreateGroupAsync(new GroupCreateRequest(members[0], Guid.NewGuid(), members[1..], "order"), ct);
            conversations[i] = (group.Conversation!.Id, members);
        }

        string recheck = Environment.GetEnvironmentVariable("YANKI_FEED_RECHECK_MS") ?? "default";
        output.WriteLine($"{Senders} concurrent senders, Poisson arrivals, {Duration.TotalSeconds:F0} s per run, {Conversations} conversations "
            + $"(30% of sends to 10 of them), feed margin {Margin.TotalMilliseconds:F0} ms, poll {PollInterval.TotalMilliseconds:F0} ms, recheck margin {recheck}");
        foreach ((int rate, int offsetMs) in new[] { (300, 0), (700, 0), (1000, 0), (700, 5), (700, 20) })
        {
            await RunAsync(conversations, rate, offsetMs, recheck);
        }
    }

    private async Task RunAsync((Guid Id, Guid[] Members)[] conversations, int rate, int offsetMs, string recheck)
    {
        CancellationToken ct = CancellationToken.None;
        var connections = fixture.Resolve<SqlConnectionSource>();
        var sources = new List<IChatMessageWriter> { fixture.Resolve<IChatMessageWriter>() };
        if (offsetMs != 0)
        {
            // A second api node whose clock is offsetMs behind: its ids are that much older than the first node's.
            sources.Add(new SqlChatMessageWriter(connections, IdSource(new OffsetClock(TimeSpan.FromMilliseconds(-offsetMs))), TimeProvider.System));
        }

        var settings = new SearchFeedSettings(Margin, 1_000) { StartReplay = TimeSpan.Zero };
        if (int.TryParse(recheck, NumberStyles.None, CultureInfo.InvariantCulture, out int recheckMs))
        {
            settings = settings with { RecheckMargin = TimeSpan.FromMilliseconds(recheckMs) };
        }

        DateTimeOffset now = await SearchSqlKit.SqlNowAsync(fixture);
        var index = new RecordingHandle();
        var feed = new SearchFeed(
            index,
            fixture.Resolve<ISearchFeedReader>(),
            fixture.Resolve<ISearchNodeSql>(),
            settings,
            new SearchFeedPosition(SearchRebuilder.LargestIdAt(now.UtcDateTime), await SearchSqlKit.MaxChangeIdAsync(fixture)),
            TimeProvider.System);

        using var stopFeed = new CancellationTokenSource();
        int rounds = 0;
        Task feeding = Task.Run(async () =>
        {
            while (!stopFeed.IsCancellationRequested)
            {
                FeedPollResult poll = await feed.PollAsync(CancellationToken.None);
                rounds++;
                if (poll.CaughtUp)
                {
                    try
                    {
                        await Task.Delay(PollInterval, stopFeed.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // Stopped.
                    }
                }
            }
        });

        // Poisson arrivals on a dedicated thread (a timer's 15 ms granularity would send in bursts).
        var tickets = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleWriter = true });
        var committed = new ConcurrentDictionary<Guid, long>();
        int failures = 0;
        var producer = new Thread(() =>
        {
            var random = new Random(rate + offsetMs);
            long start = Stopwatch.GetTimestamp();
            long end = start + (long)(Duration.TotalSeconds * Stopwatch.Frequency);
            double next = start;
            int n = 0;
            while (next < end)
            {
                next += -Math.Log(1 - random.NextDouble()) / rate * Stopwatch.Frequency;
                while (Stopwatch.GetTimestamp() < next)
                {
                    Thread.SpinWait(50);
                }

                tickets.Writer.TryWrite(n++);
            }

            tickets.Writer.Complete();
        })
        { IsBackground = true };
        producer.Start();

        Task[] senders = [.. Enumerable.Range(0, Senders).Select(w => Task.Run(async () =>
        {
            var random = new Random((w * 7919) + rate + offsetMs);
            await foreach (int n in tickets.Reader.ReadAllAsync(ct))
            {
                (Guid id, Guid[] members) = random.NextDouble() < 0.3 ? conversations[random.Next(10)] : conversations[random.Next(conversations.Length)];
                IChatMessageWriter writer = sources[n % sources.Count];
                AppendResult result = await writer.AppendAsync(new ChatAppendRequest(id, members[random.Next(members.Length)], Guid.NewGuid(), "olagan mesaj " + n.ToString(CultureInfo.InvariantCulture), null), ct);
                if (result.Status == AppendStatus.Appended)
                {
                    committed[result.Message!.Id] = Stopwatch.GetTimestamp();
                }
                else
                {
                    Interlocked.Increment(ref failures);
                }
            }
        }))];
        await Task.WhenAll(senders);
        producer.Join();

        // The settle read reaches the last rows a margin later.
        await Task.Delay(Margin + TimeSpan.FromSeconds(4));
        await stopFeed.CancelAsync();
        await feeding;

        var delays = new List<double>(committed.Count);
        int missing = 0;
        foreach ((Guid id, long at) in committed)
        {
            if (index.FirstApplied.TryGetValue(id, out long applied))
            {
                delays.Add((applied - at) * 1000.0 / Stopwatch.Frequency);
            }
            else
            {
                missing++;
            }
        }

        double[] late = [.. delays.Where(d => d >= 1_000).Order()];
        double[] early = [.. delays.Where(d => d < 1_000).Order()];
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"rate {rate}/s, id sources {sources.Count} (offset {offsetMs} ms): {committed.Count} sent ({committed.Count / Duration.TotalSeconds:F0}/s, {failures} failed), "
            + $"{rounds} feed rounds; settle read added {feed.SettleFound} ({1000.0 * feed.SettleFound / Math.Max(1, committed.Count):F2} per thousand), "
            + $"recheck added {feed.RecheckFound} ({1000.0 * feed.RecheckFound / Math.Max(1, committed.Count):F2} per thousand); never applied {missing}"));
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  send return to first apply: under 1 s {early.Length} (p50 {P(early, 0.5):F0} ms, p99 {P(early, 0.99):F0} ms, max {P(early, 1):F0} ms); "
            + $"1 s or more {late.Length} (p50 {P(late, 0.5):F0} ms, max {P(late, 1):F0} ms)"));
    }

    private static double P(double[] sorted, double p) => sorted.Length == 0 ? double.NaN : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];

    /// <summary>A second process's id source (the constructor is internal: one source per process in the product).</summary>
    private static UuidV7 IdSource(TimeProvider clock) =>
        (UuidV7)typeof(UuidV7).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, [typeof(TimeProvider)])!.Invoke([clock]);

    private sealed class OffsetClock(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + offset;
    }

    /// <summary>An index that only records when each message was first applied.</summary>
    private sealed class RecordingHandle : ISearchIndexHandle
    {
        public ConcurrentDictionary<Guid, long> FirstApplied { get; } = new();

        public string Directory => string.Empty;

        public long DocumentCount => FirstApplied.Count;

        public SearchFeedPosition? CommittedPosition => null;

        public ValueTask ApplyAsync(SearchIndexBatch batch, CancellationToken cancellationToken)
        {
            long now = Stopwatch.GetTimestamp();
            foreach (SearchDocument document in batch.Upserts)
            {
                FirstApplied.TryAdd(document.MessageId, now);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask CommitAsync(SearchFeedPosition position, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<SearchIndexPage> SearchAsync(SearchIndexQuery query, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new SearchIndexPage(SearchIndexStatus.Ok, [], ReadOnlyMemory<byte>.Empty));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
