using System.Diagnostics;
using System.Globalization;
using Xunit.Abstractions;
using Yanki.Core.Data;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// Send batch measurement (docs/m2-plan.md m2-data: p99 and lock time of concurrent writes to one conversation).
/// Runs only with <c>YANKI_BENCH=1</c>; prints its numbers. S1: one writer, sequential. S2: 16 writers on one hot
/// conversation, closed loop; the conversation row lock is the bottleneck, so 1 / throughput is the serialized
/// section (lock held from the seq UPDATE to the commit's log flush, docs/m2-measurements.md 1.2).
/// </summary>
public sealed class ChatWriteBenchmark(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private const int Members = 200;
    private const int SingleWarmup = 1_000;
    private const int SingleMeasured = 5_000;
    private const int HotWriters = 16;
    private static readonly TimeSpan HotDuration = TimeSpan.FromSeconds(15);

    private static bool Enabled => string.Equals(Environment.GetEnvironmentVariable("YANKI_BENCH"), "1", StringComparison.Ordinal);

    [RequiresSqlServerFact]
    public async Task Send_batch_latency_and_serialized_section()
    {
        if (!Enabled)
        {
            return;
        }

        CancellationToken ct = CancellationToken.None;
        Guid[] users = await fixture.CreateUsersAsync(Members, "bench-", ct);
        GroupCreateResult group = await fixture.Resolve<IConversationWriter>().CreateGroupAsync(
            new GroupCreateRequest(users[0], Guid.NewGuid(), users[1..], "bench"), ct);
        Guid conversationId = group.Conversation!.Id;
        var writer = fixture.Resolve<IChatMessageWriter>();

        Func<Guid, Task> send = async sender =>
        {
            AppendResult result = await writer.AppendAsync(new ChatAppendRequest(conversationId, sender, Guid.NewGuid(), "Merhaba, toplantı saat üçte.", null), ct);
            if (result.Status != AppendStatus.Appended)
            {
                throw new InvalidOperationException($"Unexpected {result.Status}.");
            }
        };

        for (int round = 1; round <= 3; round++)
        {
            double[] single = await SingleWriterAsync(send, users);
            (double rate, double[] hot) = await HotConversationAsync(send, users);
            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"round {round}: S1 p50 {Percentile(single, 0.50):F2} ms p99 {Percentile(single, 0.99):F2} ms | " +
                $"S2 {rate:F0}/s serialized {1000 / rate:F3} ms p99 {Percentile(hot, 0.99):F2} ms"));
        }
    }

    private static async Task<double[]> SingleWriterAsync(Func<Guid, Task> send, Guid[] users)
    {
        var latencies = new double[SingleMeasured];
        for (int i = 0; i < SingleWarmup + SingleMeasured; i++)
        {
            long start = Stopwatch.GetTimestamp();
            await send(users[i % users.Length]);
            if (i >= SingleWarmup)
            {
                latencies[i - SingleWarmup] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
        }

        return latencies;
    }

    private static async Task<(double Rate, double[] Latencies)> HotConversationAsync(Func<Guid, Task> send, Guid[] users)
    {
        var stopAt = Stopwatch.GetTimestamp() + (long)(HotDuration.TotalSeconds * Stopwatch.Frequency);
        long started = Stopwatch.GetTimestamp();
        List<double>[] perWriter = await Task.WhenAll(Enumerable.Range(0, HotWriters).Select(w => Task.Run(async () =>
        {
            var random = new Random(w);
            var mine = new List<double>();
            while (Stopwatch.GetTimestamp() < stopAt)
            {
                long start = Stopwatch.GetTimestamp();
                await send(users[random.Next(users.Length)]);
                mine.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }

            return mine;
        })));
        double seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
        double[] all = perWriter.SelectMany(l => l).ToArray();
        return (all.Length / seconds, all);
    }

    private static double Percentile(double[] values, double p)
    {
        double[] sorted = values.Order().ToArray();
        int rank = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(rank, 0, sorted.Length - 1)];
    }
}
