using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Configuration;
using Yanki.Core.Push;
using Yanki.Push.Sender;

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

    /// <summary>
    /// Configures the host of <paramref name="fixture"/>. m5-push-core: <c>webPushEnabled</c> turns push on with the allow-list
    /// <see cref="PushHost"/>, a key pair made for the run and the fake push service as the relay's client (nothing leaves the
    /// process). m5-livekit: its fake media node and the media knobs (not yet).
    /// </summary>
    public static void Configure(IServiceCollection services, FlowFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(fixture);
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
    }

    /// <summary>The <c>ring-expire</c> action; refused until m5-calls-jobs fills it.</summary>
    public static Task RingExpireAsync(IServiceProvider services, Guid? callId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        return Task.FromException(new NotSupportedException("ring-expire is not filled yet (m5-calls-jobs)."));
    }

    /// <summary>The <c>media-event</c> action; refused until m5-livekit fills it.</summary>
    public static Task MediaEventAsync(IServiceProvider services, string mediaEvent, Guid callId, Guid? userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(mediaEvent);
        return Task.FromException(new NotSupportedException("media-event is not filled yet (m5-livekit)."));
    }
}
