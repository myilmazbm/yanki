using System.ComponentModel.DataAnnotations;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Hub.Inbound;

namespace Yanki.UnitTests.Realtime.Inbound;

/// <summary>
/// The node's catch-up admission (m3-wave, m3-catchup; docs/realtime.md "Yakalama kabulü"): the bound, arrival order,
/// a started replay's later reads first, cancellation, the full queue, a user's own cap and node stop. The bound across the three kinds of read against SQL is pinned by the reconnect wave
/// test (Yanki.IntegrationTests ReconnectWaveTests), the 429 of a full queue on the routes by ChatEndpointTests.
/// </summary>
public sealed class CatchUpAdmissionTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly Guid User = Guid.NewGuid();
    private readonly TestMeterFactory _meters = new();

    public void Dispose() => _meters.Dispose();

    [Fact]
    public async Task Never_more_than_the_bound_and_waiters_are_admitted_in_arrival_order_whatever_their_kind()
    {
        using CatchUpAdmission admission = Create(maxConcurrent: 2);
        IDisposable first = (await EnterAsync(admission, CatchUpKind.Resume, CancellationToken.None))!;
        IDisposable second = (await EnterAsync(admission, CatchUpKind.Sync, CancellationToken.None))!;

        // Six waiters of the three kinds, in this order; each records when it got in and holds its slot until told.
        CatchUpKind[] kinds = [CatchUpKind.Changes, CatchUpKind.Resume, CatchUpKind.Sync, CatchUpKind.Resume, CatchUpKind.Changes, CatchUpKind.Sync];
        var admitted = new List<int>();
        var holds = kinds.Select(_ => new TaskCompletionSource()).ToArray();
        int peak = 0;
        var waiters = new List<Task>();
        for (int i = 0; i < kinds.Length; i++)
        {
            int index = i;
            waiters.Add(Task.Run(async () =>
            {
                using IDisposable? slot = await EnterAsync(admission, kinds[index], CancellationToken.None);
                lock (admitted)
                {
                    admitted.Add(index);
                    peak = Math.Max(peak, admission.InFlight);
                }

                await holds[index].Task;
            }));
            await WaitUntilAsync(() => admission.Queued == index + 1);
        }

        Assert.Equal(2, admission.InFlight);
        Assert.Empty(admitted);

        // Each slot that ends passes to the oldest waiter; a late arrival never overtakes it.
        first.Dispose();
        first.Dispose(); // a second dispose returns nothing more
        await WaitUntilAsync(() => admitted.Count == 1);
        second.Dispose();
        await WaitUntilAsync(() => admitted.Count == 2);
        for (int i = 0; i < kinds.Length; i++)
        {
            holds[i].SetResult();
            await WaitUntilAsync(() => admitted.Count == Math.Min(kinds.Length, i + 3));
        }

        await Task.WhenAll(waiters).WaitAsync(Timeout);
        Assert.Equal([0, 1, 2, 3, 4, 5], admitted);
        Assert.Equal(2, peak);
        Assert.Equal((0, 0), (admission.InFlight, admission.Queued));
    }

    [Fact]
    public async Task A_cancelled_waiter_holds_nothing_and_frees_nothing_it_did_not_hold()
    {
        using CatchUpAdmission admission = Create(maxConcurrent: 1);
        IDisposable held = (await EnterAsync(admission, CatchUpKind.Sync, CancellationToken.None))!;
        using var cancel = new CancellationTokenSource();
        Task<IDisposable?> cancelled = EnterAsync(admission, CatchUpKind.Resume, cancel.Token).AsTask();
        Task<IDisposable?> next = EnterAsync(admission, CatchUpKind.Changes, CancellationToken.None).AsTask();
        await WaitUntilAsync(() => admission.Queued == 2);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal((1, 1), (admission.InFlight, admission.Queued));
        Assert.False(next.IsCompleted);

        // The slot still belongs to its holder; when it ends it goes to the waiter behind the cancelled one.
        held.Dispose();
        using IDisposable? slot = await next.WaitAsync(Timeout);
        Assert.NotNull(slot);
        Assert.Equal((1, 0), (admission.InFlight, admission.Queued));

        // Cancelled before it asked: it never queues.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await EnterAsync(admission, CatchUpKind.Resume, cancel.Token));
        Assert.Equal(0, admission.Queued);
    }

    [Fact]
    public async Task A_full_queue_refuses_the_http_reads_while_a_resume_read_still_waits()
    {
        using CatchUpAdmission admission = Create(maxConcurrent: 1, maxQueued: 1);
        IDisposable held = (await EnterAsync(admission, CatchUpKind.Resume, CancellationToken.None))!;
        Task<IDisposable?> sync = EnterAsync(admission, CatchUpKind.Sync, CancellationToken.None).AsTask();

        Assert.Null(await EnterAsync(admission, CatchUpKind.Changes, CancellationToken.None));
        Assert.Null(await EnterAsync(admission, CatchUpKind.Sync, CancellationToken.None));
        Task<IDisposable?> resume = EnterAsync(admission, CatchUpKind.Resume, CancellationToken.None).AsTask();
        Assert.Equal(2, admission.Queued);

        held.Dispose();
        (await sync.WaitAsync(Timeout))!.Dispose();
        (await resume.WaitAsync(Timeout))!.Dispose();
        Assert.Equal((0, 0), (admission.InFlight, admission.Queued));
    }

    [Fact]
    public async Task Node_stop_ends_every_waiter_and_admits_nothing_more()
    {
        CatchUpAdmission admission = Create(maxConcurrent: 1);
        IDisposable held = (await EnterAsync(admission, CatchUpKind.Resume, CancellationToken.None))!;
        Task<IDisposable?>[] waiting = [.. Enumerable.Range(0, 3).Select(i => EnterAsync(admission, i == 0 ? CatchUpKind.Resume : CatchUpKind.Sync, CancellationToken.None).AsTask())];

        admission.Dispose();

        foreach (Task<IDisposable?> w in waiting)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => w.WaitAsync(Timeout));
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await EnterAsync(admission, CatchUpKind.Sync, CancellationToken.None));
        held.Dispose();
        Assert.Equal((0, 0), (admission.InFlight, admission.Queued));
    }

    [Fact]
    public async Task A_later_read_of_a_started_replay_goes_before_the_first_reads_that_wait()
    {
        using CatchUpAdmission admission = Create(maxConcurrent: 1);
        IDisposable held = (await EnterAsync(admission, CatchUpKind.Sync, CancellationToken.None))!;

        // With the admission full: a first resume read, a /sync, then a later read of a started replay.
        var order = new List<string>();
        Task Wait(string name, Func<ValueTask<IDisposable?>> enter) => Task.Run(async () =>
        {
            using IDisposable? slot = await enter();
            lock (order)
            {
                order.Add(name);
            }
        });

        Task first = Wait("first", async () => await admission.EnterResumeAsync(started: false, CancellationToken.None));
        await WaitUntilAsync(() => admission.Queued == 1);
        Task sync = Wait("sync", () => admission.EnterHttpAsync(CatchUpKind.Sync, User, CancellationToken.None));
        await WaitUntilAsync(() => admission.Queued == 2);
        Task later = Wait("later", async () => await admission.EnterResumeAsync(started: true, CancellationToken.None));
        await WaitUntilAsync(() => admission.Queued == 3);

        held.Dispose();
        await Task.WhenAll(first, sync, later).WaitAsync(Timeout);
        Assert.Equal(["later", "first", "sync"], order);
        Assert.Equal((0, 0), (admission.InFlight, admission.Queued));
    }

    [Fact]
    public async Task One_user_has_at_most_sixteen_http_reads_and_a_cancelled_wait_gives_its_place_back()
    {
        using CatchUpAdmission admission = Create(maxConcurrent: 1);
        IDisposable held = (await admission.EnterResumeAsync(started: false, CancellationToken.None));

        // Sixteen reads of one user wait (none runs: the slot is the resume's); the seventeenth is refused.
        using var cancel = new CancellationTokenSource();
        Task<IDisposable?>[] own = [.. Enumerable.Range(0, CatchUpAdmission.MaxHttpReadsPerUser)
            .Select(i => admission.EnterHttpAsync(i % 2 == 0 ? CatchUpKind.Changes : CatchUpKind.Sync, User, cancel.Token).AsTask())];
        Assert.Equal(CatchUpAdmission.MaxHttpReadsPerUser, admission.HttpReadsOf(User));
        Assert.Null(await admission.EnterHttpAsync(CatchUpKind.Changes, User, CancellationToken.None));
        Assert.Equal(CatchUpAdmission.MaxHttpReadsPerUser, admission.HttpReadsOf(User));

        // Another user's read still queues.
        Guid other = Guid.NewGuid();
        Task<IDisposable?> theirs = admission.EnterHttpAsync(CatchUpKind.Sync, other, CancellationToken.None).AsTask();
        Assert.False(theirs.IsCompleted);
        Assert.Equal(CatchUpAdmission.MaxHttpReadsPerUser + 1, admission.Queued);

        // Cancelled waits give their places back; the user's next read queues again.
        await cancel.CancelAsync();
        foreach (Task<IDisposable?> w in own)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => w.WaitAsync(Timeout));
        }

        Assert.Equal(0, admission.HttpReadsOf(User));
        held.Dispose();
        IDisposable? slot = await theirs.WaitAsync(Timeout);
        Assert.Equal(1, admission.HttpReadsOf(other));
        slot!.Dispose();
        Assert.Equal((0, 0, 0), (admission.HttpReadsOf(other), admission.InFlight, admission.Queued));
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(8, 0)]
    public void The_bounds_are_validated(int maxConcurrent, int maxQueued)
    {
        var options = new RealtimeOptions { CatchUpMaxConcurrentReads = maxConcurrent, CatchUpMaxQueuedReads = maxQueued };
        var results = new List<ValidationResult>();
        Assert.False(Validator.TryValidateObject(options, new ValidationContext(options), results, validateAllProperties: true));
    }

    /// <summary>A first read of a resume, or an HTTP read of <see cref="User"/>.</summary>
    private static async ValueTask<IDisposable?> EnterAsync(CatchUpAdmission admission, CatchUpKind kind, CancellationToken cancellationToken) =>
        kind == CatchUpKind.Resume
            ? await admission.EnterResumeAsync(started: false, cancellationToken)
            : await admission.EnterHttpAsync(kind, User, cancellationToken);

    private CatchUpAdmission Create(int maxConcurrent, int maxQueued = 100) =>
        new(new RealtimeOptions { CatchUpMaxConcurrentReads = maxConcurrent, CatchUpMaxQueuedReads = maxQueued }, new InboundMetrics(_meters));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(1);
        }
    }
}
