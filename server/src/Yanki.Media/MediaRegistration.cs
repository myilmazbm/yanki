using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Core.Media;
using Yanki.Media.LiveKit;
using Yanki.Media.Nodes;
using Yanki.Media.Proxy;
using Yanki.Media.Rooms;
using Yanki.Media.Webhook;

namespace Yanki.Media;

/// <summary>
/// The LiveKit integration's registration (m5-livekit): one line in <c>Modules.AddModules</c>, after <c>AddYankiData</c> and
/// the call module (m5-integration). The webhook route is mapped with the chat endpoints (api nodes).
/// </summary>
public static class MediaRegistration
{
    /// <summary>
    /// Registers <see cref="IMediaRooms"/> (<see cref="LiveKitMediaRooms"/>), <see cref="MediaPlacements"/>, the room
    /// service client, the node registry with its probe (api nodes), the webhook receiver and its dispatcher (api nodes),
    /// the readiness check (tag <c>ready</c>, degraded at worst) and the <c>media-nodes</c> doctor check. Needs what
    /// <c>AddYankiData</c> registers (<c>Yanki:Media</c>'s options, <see cref="IMediaNodeKeyStore"/>), the call store
    /// (m5-calls) for placement, <see cref="IMediaEvents"/> (m5-calls) for the webhook's events, and the host's
    /// <see cref="TimeProvider"/>, <see cref="INodeInfo"/> and meter factory. Every registration is a <c>TryAdd</c>: a test
    /// that registered a <see cref="LiveKitTransport"/> over the fake LiveKit first keeps it. Idempotent.
    /// </summary>
    public static IServiceCollection AddYankiMedia(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(static d => d.ServiceType == typeof(MediaMarker)))
        {
            return services;
        }

        services.AddSingleton<MediaMarker>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(static _ => new LiveKitTransport());
        services.TryAddSingleton<MediaNodeRegistry>();
        services.TryAddSingleton<LiveKitMetrics>();
        services.TryAddSingleton<LiveKitRoomService>();
        services.TryAddSingleton<MediaSignalAddress>();
        services.TryAddSingleton<LiveKitMediaRooms>();
        services.TryAddSingleton<IMediaRooms>(static sp => sp.GetRequiredService<LiveKitMediaRooms>());
        services.TryAddSingleton<MediaPlacements>();
        services.TryAddSingleton<MediaWebhookReceiver>();
        services.AddHostedServiceForRole<MediaWebhookDispatcher>(NodeRole.Api);
        services.AddHostedServiceForRole<MediaNodeProber>(NodeRole.Api);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDoctorCheck, MediaNodesDoctorCheck>());
        services.AddHealthChecks().AddCheck<MediaHealthCheck>(MediaHealthCheck.Name, HealthStatus.Degraded, ["ready"]);
        return services;
    }

    private sealed class MediaMarker;
}
