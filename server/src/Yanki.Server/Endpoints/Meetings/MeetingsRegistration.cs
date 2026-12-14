using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Conversations;
using Yanki.Core.Hosting;
using Yanki.Data.Calls;

namespace Yanki.Server.Endpoints.Meetings;

/// <summary>
/// M5 (m5-meetings): the meeting half of the call module, registered by <c>CallsRegistration.AddYankiCalls</c> (no line of
/// its own in <c>Modules.cs</c>): the meeting reads (<see cref="SqlMeetingStore"/>) and P19's membership step (the queue,
/// its worker on <c>api</c> nodes, and the event sink around the node's own). The sink is wrapped only when one is
/// registered already (the realtime module runs before the call module in <c>Modules.cs</c>); registering twice wraps once.
/// </summary>
public static class MeetingsRegistration
{
    /// <summary>Registers the meeting reads and the membership step.</summary>
    public static IServiceCollection AddYankiMeetings(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(static d => d.ServiceType == typeof(MeetingsMarker)))
        {
            return services;
        }

        services.AddSingleton<MeetingsMarker>();
        services.TryAddSingleton<SqlMeetingStore>();
        services.TryAddSingleton<CallMembershipWatch>();
        services.AddHostedServiceForRole<CallMembershipService>(NodeRole.Api);

        ServiceDescriptor? sink = services.LastOrDefault(static d => d.ServiceType == typeof(IChatEventSink) && !d.IsKeyedService);
        if (sink is not null)
        {
            services.Remove(sink);
            services.Add(ServiceDescriptor.Describe(
                typeof(IChatEventSink),
                sp => new CallMembershipSink(Inner(sp, sink), sp.GetRequiredService<CallMembershipWatch>()),
                sink.Lifetime));
        }

        return services;
    }

    private static IChatEventSink Inner(IServiceProvider services, ServiceDescriptor sink) =>
        (IChatEventSink)(sink.ImplementationInstance
            ?? sink.ImplementationFactory?.Invoke(services)
            ?? ActivatorUtilities.CreateInstance(services, sink.ImplementationType!));

    /// <summary>Marks the registration as done.</summary>
    private sealed class MeetingsMarker;
}
