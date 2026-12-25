using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Data;
using Yanki.Data.Lineage;

namespace Yanki.UnitTests.Data;

/// <summary>The <c>lineage</c> of <c>/sync</c>: when the stored value changes, and when a node reads it.</summary>
public sealed class HistoryLineageTests
{
    private static readonly Guid ForkA = Guid.NewGuid();
    private static readonly Guid ForkB = Guid.NewGuid();

    [Fact]
    public void The_value_changes_only_on_another_fork()
    {
        StoredLineage first = StoredLineage.Next(null, ForkA, replicated: false);
        Assert.Equal(first, StoredLineage.Parse(first.ToText()));
        Assert.Equal(first, StoredLineage.Next(first, ForkA, replicated: false));

        // An account that cannot read the fork, or lost the right, changes nothing.
        Assert.Equal(first, StoredLineage.Next(first, null, replicated: false));

        StoredLineage restored = StoredLineage.Next(first, ForkB, replicated: false);
        Assert.NotEqual(first.Value, restored.Value);
        Assert.Equal(ForkB, restored.Fork);

        // The first fork a node can read is noted under the value the clients already hold.
        StoredLineage unread = StoredLineage.Next(null, null, replicated: false);
        Assert.Equal(unread with { Fork = ForkA }, StoredLineage.Next(unread, ForkA, replicated: false));
        Assert.Equal(unread, StoredLineage.Parse(unread.ToText()));

        // In an availability group a new fork may be a failover: noted, never a reset.
        Assert.Equal(first with { Fork = ForkB }, StoredLineage.Next(first, ForkB, replicated: true));
    }

    [Fact(Timeout = 30_000)]
    public async Task A_node_reads_at_start_and_by_the_clock_never_for_a_request()
    {
        CancellationToken ct = CancellationToken.None;
        var time = new FakeTimeProvider();
        var store = new Store();
        using var lineage = new HistoryLineage(store, time, NullLogger<HistoryLineage>.Instance);

        await lineage.StartAsync(ct);
        ValueTask<string?> during = lineage.GetAsync(ct);
        Assert.False(during.IsCompleted);
        await AdvanceToReadAsync(time, store, 1);
        store.Answer("a");
        Assert.Equal("a", await during);

        for (int i = 0; i < 100; i++)
        {
            Assert.Equal("a", await lineage.GetAsync(ct));
        }

        Assert.Equal(1, store.Reads);
        time.Advance(HistoryLineage.RefreshInterval - TimeSpan.FromSeconds(1));
        Assert.Equal(1, store.Reads);

        // A failed read keeps the value.
        await AdvanceToReadAsync(time, store, 2);
        store.Fail();
        Assert.Equal("a", await lineage.GetAsync(ct));

        await AdvanceToReadAsync(time, store, 3);
        store.Answer("b");
        while (await lineage.GetAsync(ct) != "b")
        {
            await Task.Delay(1, ct);
        }

        await lineage.StopAsync(ct);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_node_that_could_not_read_serves_none()
    {
        CancellationToken ct = CancellationToken.None;
        var time = new FakeTimeProvider();
        var store = new Store();
        using var lineage = new HistoryLineage(store, time, NullLogger<HistoryLineage>.Instance);
        Assert.Null(await lineage.GetAsync(ct));

        await lineage.StartAsync(ct);
        await AdvanceToReadAsync(time, store, 1);
        store.Fail();
        Assert.Null(await lineage.GetAsync(ct));
        await lineage.StopAsync(ct);
    }

    /// <summary>The loop arms its next wait after the read before it returned; steps of a second until it has read again.</summary>
    private static async Task AdvanceToReadAsync(FakeTimeProvider time, Store store, int reads)
    {
        while (store.Reads < reads)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1, CancellationToken.None);
        }
    }

    private sealed class Store : IHistoryLineageStore
    {
        private TaskCompletionSource<HistoryLineageRead> _next = New();
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public void Answer(string value) => Swap().SetResult(new HistoryLineageRead(value, false));

        public void Fail() => Swap().SetException(new InvalidOperationException("no database"));

        public Task<HistoryLineageRead> ReadAsync(CancellationToken cancellationToken)
        {
            Task<HistoryLineageRead> answer = _next.Task;
            Interlocked.Increment(ref _reads);
            return answer.WaitAsync(cancellationToken);
        }

        public Task<string> RenewAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        private TaskCompletionSource<HistoryLineageRead> Swap() => Interlocked.Exchange(ref _next, New());

        private static TaskCompletionSource<HistoryLineageRead> New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
