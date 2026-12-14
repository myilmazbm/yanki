using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Conversations;
using Yanki.Core.Hosting;
using Yanki.Data.Calls;

namespace Yanki.Server.Endpoints.Meetings;

/// <summary>
/// M5 (m5-meetings): the meeting half of the call module, registered by <c>CallsRegistration.AddYankiCalls</c> (no line of
/// its own in <c>Modules.cs</c>): the meeting reads (<see cref="SqlMeetingStore"/>) and P19's membership step (the queue,
/// its worker on <c>api</c> nodes, and the event sink around the node's own). Registering twice wraps once.
/// </summary>
/// <remarks>
/// Order: the node's own <see cref="IChatEventSink"/> must be registered before this runs (<c>AddYankiRealtime</c>
/// before <c>AddYankiCalls</c> in <c>Modules.cs</c>); otherwise registration throws, because P19 would silently not run.
/// A sink registered after this one replaces the wrapper: <see cref="CallMembershipService"/> then refuses to start.
/// </remarks>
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

        ServiceDescriptor sink = services.LastOrDefault(static d => d.ServiceType == typeof(IChatEventSink) && !d.IsKeyedService)
            ?? throw new InvalidOperationException(
                "AddYankiCalls needs AddYankiRealtime first: no IChatEventSink is registered, so P19's membership step would not run.");

        services.AddSingleton<MeetingsMarker>();
        services.TryAddSingleton<SqlMeetingStore>();
        services.TryAddSingleton<CallMembershipWatch>();
        services.AddHostedServiceForRole<CallMembershipService>(NodeRole.Api);
        Wrap(services, sink);
        return services;
    }

    /// <summary>
    /// Puts <paramref name="sink"/> in place of the node's own event sink behind the membership step's wrapper, for a host
    /// that replaces the node's sink after the modules registered (a test host with an in-memory store, m5-integration):
    /// the wrapper is kept, so the membership step stays wired and <see cref="CallMembershipService"/> starts.
    /// </summary>
    internal static void ReplaceNodeSink(IServiceCollection services, IChatEventSink sink)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(sink);
        services.RemoveAll<IChatEventSink>();
        var descriptor = ServiceDescriptor.Singleton(sink);
        if (services.Any(static d => d.ServiceType == typeof(MeetingsMarker)))
        {
            Wrap(services, descriptor);
        }
        else
        {
            services.Add(descriptor);
        }
    }

    private static void Wrap(IServiceCollection services, ServiceDescriptor sink)
    {
        services.Remove(sink);
        services.Add(ServiceDescriptor.Describe(
            typeof(IChatEventSink),
            sp => new CallMembershipSink(Inner(sp, sink), sp.GetRequiredService<CallMembershipWatch>()),
            sink.Lifetime));
    }

    private static IChatEventSink Inner(IServiceProvider services, ServiceDescriptor sink) =>
        (IChatEventSink)(sink.ImplementationInstance
            ?? sink.ImplementationFactory?.Invoke(services)
            ?? ActivatorUtilities.CreateInstance(services, sink.ImplementationType!));

    /// <summary>Marks the registration as done.</summary>
    private sealed class MeetingsMarker;
}
