using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Yanki.Core.Calls;
using Yanki.Realtime.Contracts;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>
/// M5 (m5-calls; T1 d; docs/protocol.md "Arama ipucu (T1)", the server's rule (ii)): every time a mesh link is
/// established (first time, or back after a drop), this node reads the live calls from SQL and sends the person hint of
/// every live row (ringing or seated) to the connections of that person on this node. A call started on another node
/// while the link was down, whose hint was never replayed, so rings here within a moment of the link's return. Every node
/// repairs its own connections; nothing goes to the bus.
/// </summary>
/// <remarks>
/// The read is <see cref="ICallStore.ReadLiveCallsAsync"/>: every live call of the cluster, a page at a time, one pass per
/// node and link event (not one read per person); the rows of people without a connection here are skipped. Link events
/// that arrive while a pass runs are folded into one more pass after it. Runs on <c>api</c> nodes (where delivery is); a
/// node without the call store does nothing.
/// </remarks>
internal sealed class CallLinkRepair(LocalDelivery delivery, CallHintPublisher hints, IServiceProvider services, TimeProvider time, ILogger<CallLinkRepair> logger)
{
    /// <summary>Calls per page of the live-call read.</summary>
    internal const int PageSize = 200;

    private readonly Lazy<ICallStore?> _store = new(services.GetService<ICallStore>);
    private readonly Lazy<CallRingAnnouncer?> _announcer = new(services.GetService<CallRingAnnouncer>);
    private int _state; // 0 idle, 1 running, 2 running with another pass requested
    private CancellationToken _stopping;

    /// <summary>The pass that runs now, if any (tests).</summary>
    internal Task Current { get; private set; } = Task.CompletedTask;

    /// <summary>Starts listening to the node's link events (once, at start).</summary>
    public void Attach(CancellationToken stopping)
    {
        _stopping = stopping;
        delivery.AttachLinkObserver(OnLinkEvent);
    }

    /// <summary>
    /// A link event: an established or restored link schedules a pass (never waits on the mesh's loop); a link that drops
    /// uncontrolled, or ended by a gap (a numbered frame was skipped, perhaps the very stop), asks the node's ring announcer
    /// for a pass at once (P70: it remembers the rows that rang here through the link while they still ring, so their stop
    /// is told while the link is down).
    /// </summary>
    internal void OnLinkEvent(ClusterLinkEvent linkEvent)
    {
        if (linkEvent.Kind is ClusterLinkEventKind.LostUncontrolled or ClusterLinkEventKind.Gap)
        {
            _announcer.Value?.RequestPass();
            return;
        }

        if (linkEvent.Kind is not (ClusterLinkEventKind.Established or ClusterLinkEventKind.Restored) || _store.Value is null)
        {
            return;
        }

        Request();
    }

    /// <summary>Runs a pass now, or one more after the running one.</summary>
    internal void Request()
    {
        while (true)
        {
            int state = Volatile.Read(ref _state);
            if (state == 0)
            {
                if (Interlocked.CompareExchange(ref _state, 1, 0) == 0)
                {
                    Current = Task.Run(LoopAsync, CancellationToken.None);
                    return;
                }
            }
            else if (state == 1)
            {
                if (Interlocked.CompareExchange(ref _state, 2, 1) == 1)
                {
                    return;
                }
            }
            else
            {
                return;
            }
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed pass is logged; the clients' read and the re-announce restore the hints, and the next link event runs again.")]
    private async Task LoopAsync()
    {
        do
        {
            Volatile.Write(ref _state, 1);
            try
            {
                await PassAsync(_stopping);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                Volatile.Write(ref _state, 0);
                return;
            }
            catch (Exception ex)
            {
                CallHintLog.RepairFailed(logger, ex);
            }
        }
        while (Interlocked.CompareExchange(ref _state, 0, 1) != 1);
    }

    /// <summary>One pass over every live call; returns the hints queued.</summary>
    internal async Task<int> PassAsync(CancellationToken cancellationToken)
    {
        if (_store.Value is not { } store || delivery.Targets.UserCount == 0)
        {
            return 0;
        }

        long started = Stopwatch.GetTimestamp();
        int calls = 0;
        int sent = 0;
        LiveCallCursor? cursor = null;
        while (true)
        {
            DateTime now = time.GetUtcNow().UtcDateTime;
            IReadOnlyList<LiveCallRead> page = await store.ReadLiveCallsAsync(cursor, PageSize, now, cancellationToken);
            foreach (LiveCallRead call in page)
            {
                calls++;
                sent += hints.RepairLocal(call.Call, time.GetUtcNow().UtcDateTime);
            }

            if (page.Count < PageSize)
            {
                break;
            }

            cursor = LiveCallCursor.After(page[^1]);
        }

        double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        CallHintLog.RepairDone(logger, calls, sent, elapsedMs);
        return sent;
    }
}

/// <summary>Attaches <see cref="CallLinkRepair"/> to the node's delivery at start (<c>api</c> nodes).</summary>
internal sealed class CallLinkRepairService(IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        services.GetService<CallLinkRepair>()?.Attach(services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
