using Yanki.Data.Calls;
using Yanki.Realtime.Hub.Delivery;
using Yanki.Server.Endpoints.Meetings;

namespace Yanki.Server.Endpoints.Calls;

/// <summary>
/// M5 (m5-calls): the one registration of the call module, for <c>api</c> nodes: the store and the transitions
/// (<c>Yanki.Data.Calls</c>), the media side's events (<c>IMediaEvents</c>), the call hints and their repair when a mesh
/// link returns (<c>Yanki.Realtime</c>). The connection announcement of level 5 and the call routes need nothing more
/// (the routes resolve this module on first use and answer 501 without it). <c>Modules.cs</c> is the lead's: the line
/// <c>services.AddYankiCalls();</c> belongs in the api module next to <c>AddYankiChatEndpoints</c> (m5-integration adds it);
/// <c>IMediaRooms</c> comes from m5-livekit.
/// </summary>
public static class CallsRegistration
{
    /// <summary>Registers the call module (with <c>TryAdd</c>: a test double registered earlier wins).</summary>
    public static IServiceCollection AddYankiCalls(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        CallDataRegistration.Register(services);
        CallRealtimeRegistration.Register(services);
        services.AddYankiMeetings();
        return services;
    }
}
