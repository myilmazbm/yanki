using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Data;
using Yanki.Search.Hosting;

namespace Yanki.ContractTests.Flows.Runner;

/// <summary>
/// The <c>index-sync</c> server action (docs/protocol.md "M3 ekleri"): waits until the host's search index has applied
/// every change committed before the action. The node says so itself: its feed state, written next to the index with
/// each commit, carries the safe point (<see cref="FeedState.SafeAt"/>): SQL Server's clock at a moment the committed
/// cursors had caught up with everything. The action reads SQL Server's clock first and waits for a safe point at or
/// after it. Nothing of the node is driven or faked: a missed message or change keeps the safe point back and the flow's
/// next search shows it.
/// </summary>
internal static class FlowIndexSync
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    public static async Task WaitAsync(IServiceProvider services, string indexDirectory, CancellationToken cancellationToken)
    {
        DateTime now = await SqlNowAsync(services.GetRequiredService<SqlConnectionSource>(), cancellationToken);
        var root = new SearchIndexRoot(indexDirectory);
        var host = services.GetRequiredService<SearchIndexHost>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Limit);
        try
        {
            while (true)
            {
                if (host.IsReady && SafeAt(root) is { } safeAt && safeAt >= now)
                {
                    return;
                }

                await Task.Delay(50, limit.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"index-sync: the search node did not catch up with {now:O} within {Limit.TotalSeconds} s (state {host.State}).");
        }
    }

    private static DateTime? SafeAt(SearchIndexRoot root)
    {
        try
        {
            return root.ReadCurrent() is { } generation ? root.ReadFeedState(generation)?.SafeAt : null;
        }
        catch (IOException)
        {
            return null; // being replaced; the next round reads it
        }
    }

    private static async Task<DateTime> SqlNowAsync(SqlConnectionSource connections, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT SYSUTCDATETIME();";
        return DateTime.SpecifyKind((DateTime)(await command.ExecuteScalarAsync(cancellationToken))!, DateTimeKind.Utc);
    }
}
