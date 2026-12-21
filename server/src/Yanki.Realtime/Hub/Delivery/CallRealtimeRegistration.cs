using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Calls;
using Yanki.Core.Hosting;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>
/// M5 (m5-calls): the realtime half of calls: <see cref="ICallHints"/> over local delivery and the mesh, the hints'
/// repair when a mesh link is established (T1 d), and the node's own re-announce of ringing rows (P70,
/// <see cref="CallRingAnnouncer"/>). Called by <c>Yanki.Server.Endpoints.Calls.CallsRegistration.AddYankiCalls</c>,
/// on <c>api</c> nodes (where delivery runs). <c>TryAdd</c>: a test double registered earlier wins.
/// </summary>
public static class CallRealtimeRegistration
{
    /// <summary>Registers the call hints and the repair.</summary>
    public static IServiceCollection Register(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<CallHintPublisher>();
        services.TryAddSingleton<ICallHints>(static sp => sp.GetRequiredService<CallHintPublisher>());
        services.TryAddSingleton<CallLinkRepair>();
        services.AddHostedServiceForRole<CallLinkRepairService>(NodeRole.Api);

        // P70: every api node rings its own connections from SQL (rule (i)).
        services.AddMetrics();
        services.TryAddSingleton<CallRingMetrics>();
        services.TryAddSingleton<CallRingAnnouncer>();
        services.AddHostedServiceForRole<CallRingAnnouncerService>(NodeRole.Api);
        return services;
    }
}
