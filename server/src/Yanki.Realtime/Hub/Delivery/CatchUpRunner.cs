using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Yanki.Core.Data;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>
/// Server-side catch-up (plan T3 i): for every link event that carries a window, reads every message written
/// since <see cref="CatchUpWindow.FromUtc"/> to the end (<see cref="IDeliveryReader.ReadRecentAsync"/>) and
/// passes each through its conversation's sequencer, which drops what this node already delivered and
/// applies membership with the row's <c>members_rev</c> (so a member removed while a link was down gets
/// nothing). Runs the windows exactly as the mesh computed them, one run at a time, and reports the moment each run
/// starts reading to the bus, which records it as that run's upper bound (the next periodic run's base).
/// </summary>
internal sealed class CatchUpRunner
{
    internal const int PageSize = 500;
    private static readonly TimeSpan[] RetryBackoff = [TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

    private readonly Channel<ClusterLinkEvent> _requests =
        Channel.CreateUnbounded<ClusterLinkEvent>(new UnboundedChannelOptions { SingleReader = true });

    private readonly LocalDelivery _delivery;
    private readonly DeliveryReaders _readers;
    private readonly DeliveryMetrics _metrics;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<CatchUpRunner> _logger;

    public CatchUpRunner(LocalDelivery delivery, DeliveryReaders readers, DeliveryMetrics metrics, TimeProvider timeProvider, ILogger<CatchUpRunner> logger)
    {
        _delivery = delivery;
        _readers = readers;
        _metrics = metrics;
        _timeProvider = timeProvider;
        _logger = logger;
        delivery.AttachCatchUp(this);
    }

    /// <summary>Queues a run (from the mesh's receive loop: never blocks).</summary>
    public void Request(ClusterLinkEvent linkEvent) => _requests.Writer.TryWrite(linkEvent);

    /// <summary>Runs queued windows until <paramref name="cancellationToken"/> ends; a run that fails, however, is logged and the next one runs.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "One failed run must not cost the node; its messages reach the clients through reconciliation (T3 iii).")]
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (ClusterLinkEvent linkEvent in _requests.Reader.ReadAllAsync(cancellationToken))
            {
                if (linkEvent.CatchUp is { } window)
                {
                    try
                    {
                        // The run's upper bound is the moment it starts reading (IDeliveryReader.ReadRecentAsync, S9).
                        _delivery.Bus.CatchUpRunStarted(linkEvent, _timeProvider.GetUtcNow().UtcDateTime);
                        await RunOnceAsync(linkEvent.Kind, window, cancellationToken);
                    }
                    catch (Exception) when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        string trigger = DeliveryMetrics.Values.Trigger(linkEvent.Kind);
                        DeliveryLog.CatchUpFailed(_logger, trigger, 1, ex);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host is stopping.
        }
    }

    /// <summary>One run of one window; returns the messages read.</summary>
    internal async Task<long> RunOnceAsync(ClusterLinkEventKind trigger, CatchUpWindow window, CancellationToken cancellationToken)
    {
        string triggerTag = DeliveryMetrics.Values.Trigger(trigger);
        _metrics.CatchUpRun(triggerTag);
        Guid? afterId = null;
        long read = 0;
        while (true)
        {
            RecentPage? page = await ReadPageAsync(triggerTag, window.FromUtc, afterId, cancellationToken);
            if (page is null)
            {
                return read;
            }

            foreach (RecentMessage message in page.Messages)
            {
                _delivery.PostCatchUp(message.Message, message.MembersRev);
            }

            read += page.Messages.Count;
            _metrics.CatchUpRead(page.Messages.Count);
            if (page.NextAfterId is null)
            {
                DeliveryLog.CatchUpCompleted(_logger, triggerTag, read, window.FromUtc);
                return read;
            }

            afterId = page.NextAfterId;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Any failed read but the stop is retried with the back-off, then logged and given up.")]
    private async Task<RecentPage?> ReadPageAsync(string trigger, DateTime fromUtc, Guid? afterId, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await _readers.Delivery.ReadRecentAsync(fromUtc, afterId, PageSize, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Whatever the failure: the bus already counts this window as run, so no later run would read it again.
                if (attempt < RetryBackoff.Length)
                {
                    await Task.Delay(RetryBackoff[attempt], _timeProvider, cancellationToken);
                    continue;
                }

                // Clients still converge through reconciliation (T3 iii).
                DeliveryLog.CatchUpFailed(_logger, trigger, attempt + 1, ex);
                return null;
            }
        }
    }
}
