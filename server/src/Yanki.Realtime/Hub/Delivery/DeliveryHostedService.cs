using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>
/// Local delivery's background work, on <c>api</c> nodes only (role-gated): subscribes the node's receiver to
/// the cluster bus, runs catch-up, and sweeps once a second (idle sequencers, stale member cache entries,
/// focus sets due for re-validation).
/// </summary>
internal sealed class DeliveryHostedService(
    IClusterBus bus,
    IClusterReceiver receiver,
    LocalDelivery delivery,
    CatchUpRunner catchUp,
    MemberCache memberCache,
    TimeProvider timeProvider,
    ILogger<DeliveryHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CacheSweepInterval = TimeSpan.FromSeconds(10);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failing sweep must not stop delivery; it is logged and the next tick runs.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Synchronous part of StartAsync: nothing arrives from the bus before this subscription.
        using IDisposable subscription = bus.Subscribe(receiver);
        Task catchUpLoop = catchUp.RunAsync(stoppingToken);

        using var timer = new PeriodicTimer(SweepInterval, timeProvider);
        DateTimeOffset nextCacheSweep = timeProvider.GetUtcNow() + CacheSweepInterval;
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    delivery.SweepPipelines();
                    if (timeProvider.GetUtcNow() >= nextCacheSweep)
                    {
                        memberCache.Sweep();
                        nextCacheSweep = timeProvider.GetUtcNow() + CacheSweepInterval;
                    }

                    await delivery.RevalidateFocusAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    DeliveryLog.SweepFailure(logger, ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Host is shutting down.
        }

        await catchUpLoop;
    }
}
