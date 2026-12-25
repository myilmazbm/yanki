using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Yanki.Core.Data;
using Yanki.Core.Media;
using Yanki.Media.LiveKit;

namespace Yanki.Media.Webhook;

/// <summary>
/// Hands verified webhook events to the call code (<see cref="IMediaEvents"/>, m5-calls) after the webhook was answered.
/// Events are split over <see cref="Partitions"/> bounded queues by room, each drained in order by one loop, so the
/// events of one room keep LiveKit's order and one slow call does not hold every room. A failure is one rate-gated line
/// (5305) and the event is dropped: the reconciliation (T4) repairs what a lost event leaves. Started on api nodes (the
/// webhook route is mapped there). <see cref="DispatchAsync"/> is the same handling, awaited: the flows' server runner
/// uses it for its simulated media events.
/// </summary>
public sealed class MediaWebhookDispatcher : BackgroundService
{
    /// <summary>The number of queues.</summary>
    public const int Partitions = 4;

    /// <summary>Events one queue holds; a full queue answers the webhook 503 (LiveKit retries).</summary>
    public const int QueueCapacity = 2048;

    private static readonly TimeSpan LogInterval = TimeSpan.FromMinutes(1);

    private readonly Channel<MediaWebhookEvent>[] _queues;
    private readonly IServiceProvider _services;
    private readonly LiveKitRoomService _roomService;
    private readonly ILogger<MediaWebhookDispatcher> _logger;
    private readonly LogRateGate _gate;
    private IMediaEvents? _events;

    /// <summary>Creates the dispatcher; <see cref="IMediaEvents"/> is resolved at the first event.</summary>
    public MediaWebhookDispatcher(IServiceProvider services, LiveKitRoomService roomService, TimeProvider time, ILogger<MediaWebhookDispatcher> logger)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(roomService);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _services = services;
        _roomService = roomService;
        _logger = logger;
        _gate = new LogRateGate(LogInterval, time);
        _queues = new Channel<MediaWebhookEvent>[Partitions];
        for (int i = 0; i < Partitions; i++)
        {
            _queues[i] = Channel.CreateBounded<MediaWebhookEvent>(new BoundedChannelOptions(QueueCapacity)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait,
            });
        }
    }

    /// <summary>Queues <paramref name="received"/>; false when its queue is full.</summary>
    public bool TryEnqueue(MediaWebhookEvent received)
    {
        ArgumentNullException.ThrowIfNull(received);
        int partition = (int)((uint)StringComparer.Ordinal.GetHashCode(received.RoomName) % Partitions);
        return _queues[partition].Writer.TryWrite(received);
    }

    /// <summary>
    /// Handles one event now: a call's participant or room event goes to <see cref="IMediaEvents"/> with the node and
    /// LiveKit's room id it came from; a doctor's probe room gets its marker. Returns once the call code returned.
    /// </summary>
    public async Task<MediaEventOutcome?> DispatchAsync(MediaWebhookEvent received, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(received);
        if (received.Name == MediaWebhookEvent.RoomStarted)
        {
            if (received.RoomName.StartsWith(MediaWebhookEvent.DoctorRoomPrefix, StringComparison.Ordinal))
            {
                await _roomService.UpdateRoomMetadataAsync(received.NodeName, received.RoomName, MediaWebhookEvent.DoctorMarker, cancellationToken)
                    .ConfigureAwait(false);
            }

            return null;
        }

        if (received.CallId is not { } callId)
        {
            return null;
        }

        IMediaEvents events = _events ??= _services.GetRequiredService<IMediaEvents>();
        MediaEventSource source = received.Source(callId);
        switch (received.Name)
        {
            case MediaWebhookEvent.RoomFinished:
                return await events.RoomFinishedAsync(source, cancellationToken).ConfigureAwait(false);
            case MediaWebhookEvent.ParticipantJoined when received.UserId is { } joined:
                return await events.ParticipantJoinedAsync(source, joined, received.ParticipantSid!, cancellationToken).ConfigureAwait(false);
            case MediaWebhookEvent.ParticipantLeft when received.UserId is { } left:
                return await events.ParticipantLeftAsync(source, left, received.ParticipantSid!, cancellationToken).ConfigureAwait(false);
            default:
                return null;
        }
    }

    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(_queues.Select(queue => DrainAsync(queue.Reader, stoppingToken)));

    /// <summary>One queue's loop: ends only with the stop. Its end would be unseen (the other queues' loops go on) while its rooms' events wait forever.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Whatever one event meets is logged and the event is dropped; the reconciliation repairs what it leaves.")]
    private async Task DrainAsync(ChannelReader<MediaWebhookEvent> reader, CancellationToken stoppingToken)
    {
        await foreach (MediaWebhookEvent received in reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await DispatchAsync(received, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (_logger.IsEnabled(LogLevel.Warning) && _gate.TryEnter(out long suppressed))
                {
                    string name = received.MetricName;
                    string node = received.NodeName;
                    Guid callId = received.CallId ?? Guid.Empty;
                    string type = ex.GetType().Name;
                    LiveKitLog.WebhookEventFailed(_logger, name, node, callId, type, suppressed);
                }
            }
        }
    }
}
