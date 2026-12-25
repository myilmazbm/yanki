using Microsoft.Extensions.Hosting;
using Yanki.Media.LiveKit;

namespace Yanki.Media.Nodes;

/// <summary>
/// T6: probes every configured media node every <see cref="Period"/> (at once at start, and at once when a room service
/// call reports a node away), each probe one <c>ListRooms</c> with this node's key within <see cref="ProbeTimeout"/>
/// (<see cref="LiveKitRoomService.ProbeAsync"/>). The client rule of T6 asks "where is my call" two seconds after its
/// signalling dropped and keeps asking every few seconds; a node that died is unhealthy here after
/// <see cref="MediaNodeRegistry.FailuresToUnhealthy"/> failed probes, within about
/// <c>FailuresToUnhealthy × (Period + ProbeTimeout)</c>, so the answer moves the call within a few seconds. Started on
/// api nodes (where calls are placed and moved).
/// </summary>
public sealed class MediaNodeProber(MediaNodeRegistry nodes, LiveKitRoomService service) : BackgroundService
{
    /// <summary>The time between two probes of a node.</summary>
    public static readonly TimeSpan Period = TimeSpan.FromSeconds(2);

    /// <summary>The time a probe may take.</summary>
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(1500);

    /// <summary>Probes every node once (the loop's body; tests call it to settle health without waiting).</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Whatever a probe meets counts against its node; it must not end the loop.")]
    public Task ProbeAllAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(nodes.Names.Select(async node =>
        {
            MediaNodeFailure? failure;
            try
            {
                failure = await service.ProbeAsync(node, ProbeTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // Whatever else a probe meets counts against the node; it never ends the loop (a fault would stop the host).
                failure = MediaNodeFailure.Unreachable;
            }

            nodes.RecordProbe(node, failure);
        }));

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!nodes.AnyConfigured)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            await ProbeAllAsync(stoppingToken).ConfigureAwait(false);
            try
            {
                await nodes.WaitAsync(Period, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
