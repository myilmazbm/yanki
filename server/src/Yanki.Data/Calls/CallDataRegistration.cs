using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Calls;
using Yanki.Core.Media;

namespace Yanki.Data.Calls;

/// <summary>
/// M5 (m5-calls): the data half of calls: the store (<see cref="ICallStore"/>, <see cref="ICallAccessStore"/>), the
/// transition runner (<see cref="CallTransitions"/>) and the media side's events (<see cref="IMediaEvents"/>). Called by
/// <c>Yanki.Server.Endpoints.Calls.CallsRegistration.AddYankiCalls</c>. Needs <c>AddYankiData</c> (the connection source and
/// <c>Yanki:Media</c>) and an <see cref="ICallHints"/>. <c>TryAdd</c>: a test double registered earlier wins.
/// </summary>
public static class CallDataRegistration
{
    /// <summary>Registers the store, the runner and the media events.</summary>
    public static IServiceCollection Register(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<SqlCallStore>();
        services.TryAddSingleton<ICallStore>(static sp => sp.GetRequiredService<SqlCallStore>());
        services.TryAddSingleton<ICallAccessStore>(static sp => sp.GetRequiredService<SqlCallStore>());
        services.TryAddSingleton<CallTransitions>();
        services.TryAddSingleton<SqlMeetingStore>();
        services.TryAddSingleton<IMediaEvents, CallMediaEvents>();
        return services;
    }
}
