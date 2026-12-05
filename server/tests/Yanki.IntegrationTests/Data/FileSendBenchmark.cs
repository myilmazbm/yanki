using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;
using Yanki.Core.Data;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// M4 (m4-files-message): the send of a file message (one attachment, bound under the conversation lock) on the
/// database of <see cref="HotPathBenchmark"/>, next to the text send it measures. After the change only (the build
/// before it has no file send). Runs only with <c>YANKI_BENCH=1</c> and <c>YANKI_BENCH_DB</c>; prints its numbers.
/// </summary>
public sealed class FileSendBenchmark(ITestOutputHelper output)
{
    [Fact]
    public async Task Send_of_a_file_message_in_the_hot_conversation()
    {
        if (!HotPathBenchmark.Enabled)
        {
            return;
        }

        CancellationToken ct = CancellationToken.None;
        await using ServiceProvider services = await BenchDatabase.OpenAsync(ct);
        BenchDatabase.Population population = await BenchDatabase.PopulateAsync(services, output, ct);
        var writer = services.GetRequiredService<IChatMessageWriter>();
        Guid sender = population.HotMembers[0];

        var measure = new HotPathBenchmark(output);
        for (int round = 1; round <= 2; round++)
        {
            Guid[] pool = await FileMessageSeed.InsertAsync(
                BenchDatabase.ConnectionString,
                DateTime.UtcNow,
                ct,
                [.. Enumerable.Range(0, 3_300).Select(_ => new FileMessageSeed.Row(population.Hot, sender))]);
            int next = 0;
            await measure.MeasureAsync($"r{round} send, one attachment, hot conversation", async () =>
            {
                AppendResult result = await writer.AppendAsync(
                    new ChatAppendRequest(population.Hot, sender, Guid.NewGuid(), "ek", null, AttachmentIds: [pool[next++]]), ct);
                return result.Status == AppendStatus.Appended ? result : throw new InvalidOperationException(result.Status.ToString());
            });
        }
    }
}
