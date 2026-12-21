using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Yanki.Core.Calls;
using Yanki.Core.Hosting;
using Yanki.Data;
using Yanki.Data.Calls;
using Yanki.Server.CallJobs;
using Yanki.Core.Configuration;
using Yanki.Core.Media;
using Yanki.Core.Push;
using Yanki.Media;
using Yanki.Media.LiveKit;
using Yanki.Media.Webhook;
using Yanki.Push.Sender;
using Yanki.Testing.Media;

namespace Yanki.ContractTests.Flows.Runner;

/// <summary>
/// M5 (docs/protocol.md "M5 ekleri"): the server runner's hooks for a level-5 flow, the seams behind which wave 1 puts
/// the behaviour. m5-contracts wrote them empty: <see cref="Configure"/> changes nothing and the two actions refuse, so a
/// flow that uses them fails naming the package that fills it (no level-5 flow exists before that package brings one).
/// <list type="bullet">
/// <item><see cref="Configure"/>: m5-livekit registers its fake media node (the room service, the token's node, the
/// webhook's events) in place of a real one, and maps the flow's M5 knobs (<c>ringMaxMembers</c>,
/// <c>maxCallParticipants</c>, <c>userCallStartBurst</c>, <c>userCallStartPerMinute</c> onto the media options;
/// <c>webPushEnabled</c> onto the push options with a key pair made for the run and m5-push-core's fake push service).
/// A host without a level-5 flow keeps the product's services.</item>
/// <item><see cref="RingExpireAsync"/>: m5-calls-jobs runs the ring deadline's work for the call (every ringing call when
/// none is named) as if its deadline had passed, and returns once it is committed and its hints published.</item>
/// <item><see cref="MediaEventAsync"/>: m5-livekit delivers the event through the same path its webhook takes (the call's
/// own node and room, the participant's current LiveKit session), and returns once m5-calls' handling committed and
/// published.</item>
/// </list>
/// </summary>
internal static class FlowCalls
{
    /// <summary>The push service host a flow's subscriptions name (<c>webPushEnabled</c>; the allow-list's one entry).</summary>
    public const string PushHost = "push.example.net";

    /// <summary>The fake media node of a level-5 flow.</summary>
    internal const string FlowMediaNode = "flow-media";

    private static int _sessions;

    /// <summary>
    /// Configures the host of <paramref name="fixture"/>. m5-push-core: <c>webPushEnabled</c> turns push on with the allow-list
    /// <see cref="PushHost"/>, a key pair made for the run and the fake push service as the relay's client (nothing leaves the
    /// process). For a level-5 flow (m5-livekit): the media module over one fake LiveKit node (<see cref="FakeLiveKit"/>:
    /// rooms, tokens, no webhooks of its own; the flow's media events come from <see cref="MediaEventAsync"/>), its key in
    /// memory, a public address for the seat's signalling address when the host has none, and the four call knobs on
    /// <c>Yanki:Media</c>.
    /// </summary>
    public static void Configure(IServiceCollection services, FlowFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(fixture);

        // m5-calls-jobs: the rig never ends a ring by the clock and sends no re-announcement during a flow
        // (docs/protocol.md): the call jobs' worker does not run in a flow host; ring-expire runs the ring pass instead.
        // m5-ring-own-node (P70): nor does the node's own re-announce. AddHostedServiceForRole registers a factory of
        // RoleGatedHostedService<T>: its return type names it.
        for (int i = services.Count - 1; i >= 0; i--)
        {
            ServiceDescriptor d = services[i];
            if (d.ServiceType == typeof(IHostedService)
                && (d.ImplementationFactory?.Method.ReturnType == typeof(RoleGatedHostedService<CallJobsWorker>)
                    || d.ImplementationFactory?.Method.ReturnType == typeof(RoleGatedHostedService<global::Yanki.Realtime.Hub.Delivery.CallRingAnnouncerService>)))
            {
                services.RemoveAt(i);
            }
        }

        if (fixture.Limits.TryGetValue("webPushEnabled", out double push) && push == 1)
        {
            services.PostConfigure<PushOptions>(static o =>
            {
                o.Enabled = true;
                o.DirectSend = false;
                o.AllowedHosts = [PushHost];
                o.Subject = "mailto:push-admin@corp.example";
                o.Relay.Url = "https://relay.corp.example:9445";
                o.Relay.AllowedThumbprints = [new string('A', 40)];
            });
            services.RemoveAll<IWebPushKeyStore>();
            services.AddSingleton<IWebPushKeyStore>(new FakeWebPushKeyStore());
            services.RemoveAll<IPushTransport>();
            services.AddSingleton<IPushTransport>(new FakePushService());
        }

        if (fixture.FeatureLevel < FlowFixture.M5FeatureLevel)
        {
            return;
        }

        var livekit = new FakeLiveKit();
        FakeLiveKitNode node = livekit.AddNode(FlowMediaNode, new MediaNodeKey("APIflow", "flow-media-secret-0123456789abcdef0123456789"));
        services.AddSingleton(livekit);
        services.RemoveAll<LiveKitTransport>();
        services.AddSingleton(livekit.Transport());
        services.RemoveAll<IMediaNodeKeyStore>();
        services.AddSingleton<IMediaNodeKeyStore>(new FlowMediaKeys(node.Key));
        services.AddYankiMedia();
        services.PostConfigure<ServerOptions>(o => o.PublicUrl ??= "http://localhost");
        services.PostConfigure<MediaOptions>(o =>
        {
            o.Nodes = [new MediaNodeOptions { Name = node.Name, Url = node.Address.ToString() }];
            if (fixture.Limits.TryGetValue("ringMaxMembers", out double ring))
            {
                o.RingLimit = (int)ring;
            }

            if (fixture.Limits.TryGetValue("maxCallParticipants", out double seats))
            {
                o.ParticipantLimit = (int)seats;
            }

            if (fixture.Limits.TryGetValue("userCallStartBurst", out double burst))
            {
                o.CallStartBurst = (int)burst;
            }

            if (fixture.Limits.TryGetValue("userCallStartPerMinute", out double rate))
            {
                o.CallStartsPerMinute = rate;
            }
        });
    }

    /// <summary>
    /// The <c>ring-expire</c> action (m5-calls-jobs): the deadline of the named call (of every call with a ringing row when
    /// none is named) is brought to this instant of the node's clock, then the ring chain's pass runs once on this node,
    /// with the product's own decision, write, hints and card. The flows' rig never lets a ring end by its clock: the
    /// chain's worker does not run in a flow host (<see cref="Configure"/> removes it), this step ends the ring. Returns once the pass's writes are committed and published.
    /// </summary>
    public static async Task RingExpireAsync(IServiceProvider services, Guid? callId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        CallRingPass pass = services.GetService<CallRingPass>()
                            ?? throw new InvalidOperationException("ring-expire needs the call jobs (AddYankiCallJobs, registered by m5-integration).");
        CallTransitions transitions = services.GetRequiredService<CallTransitions>();
        SqlConnectionSource connections = services.GetRequiredService<SqlConnectionSource>();
        DateTime now = transitions.Now();
        await using (SqlConnection connection = await connections.OpenAsync(cancellationToken))
        await using (SqlCommand command = connection.CreateCommand())
        {
            // The ringing index's whole predicate, and the version untouched: a request racing this step is decided as usual.
            command.CommandText =
                "UPDATE dbo.calls SET ring_deadline = @now WHERE state < 2 AND ring_deadline IS NOT NULL AND ring_deadline > @now AND (@id IS NULL OR id = @id);";
            command.Parameters.Add("@now", System.Data.SqlDbType.DateTime2).Value = now;
            command.Parameters.Add("@id", System.Data.SqlDbType.UniqueIdentifier).Value = callId is { } id ? id : DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await pass.PassAsync(callId, transitions, cancellationToken);
    }

    /// <summary>
    /// The <c>media-event</c> action (m5-livekit): the event the call's own node would post, built from the call's
    /// placement (its node and LiveKit room id) and handed to the webhook's dispatcher, the same path a verified webhook
    /// takes; returns once the call code returned. <c>participant-joined</c> brings a new LiveKit session for the person;
    /// <c>participant-left</c> names the session the person's seat holds now.
    /// </summary>
    public static async Task MediaEventAsync(IServiceProvider services, string mediaEvent, Guid callId, Guid? userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(mediaEvent);
        CallSnapshot call = await services.GetRequiredService<ICallStore>().ReadAsync(callId, cancellationToken)
                            ?? throw new InvalidOperationException($"media-event: no call {callId}.");
        if (call.MediaNode is null || call.MediaRoomId is null)
        {
            throw new InvalidOperationException($"media-event: call {callId} has no room yet.");
        }

        string room = MediaNames.RoomName(callId);
        string id = "EV_flow_" + Interlocked.Increment(ref _sessions).ToString(System.Globalization.CultureInfo.InvariantCulture);
        MediaWebhookEvent received = mediaEvent switch
        {
            "participant-joined" => new MediaWebhookEvent(
                call.MediaNode, MediaWebhookEvent.ParticipantJoined, id, room, call.MediaRoomId, Person(userId), "PA_flow_" + id[8..]),
            "participant-left" => new MediaWebhookEvent(
                call.MediaNode, MediaWebhookEvent.ParticipantLeft, id, room, call.MediaRoomId, Person(userId),
                call.SeatOf(userId!.Value)?.MediaSessionId ?? "PA_flow_none"),
            "room-finished" => new MediaWebhookEvent(call.MediaNode, MediaWebhookEvent.RoomFinished, id, room, call.MediaRoomId, null, null),
            _ => throw new NotSupportedException($"media-event: unknown event '{mediaEvent}'."),
        };
        await services.GetRequiredService<MediaWebhookDispatcher>().DispatchAsync(received, cancellationToken);
    }

    private static string Person(Guid? userId) =>
        userId?.ToString("D") ?? throw new InvalidOperationException("media-event: a participant event names a user.");

    /// <summary>The fake node's key, in memory.</summary>
    private sealed class FlowMediaKeys(MediaNodeKey key) : IMediaNodeKeyStore
    {
        public ValueTask<MediaNodeKey?> GetAsync(string nodeName, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaNodeKey?>(nodeName == FlowMediaNode ? key : null);

        public Task SetAsync(string nodeName, MediaNodeKey key, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
