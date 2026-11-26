using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Sessions;

namespace Yanki.Realtime.Sessions;

/// <summary>Registers the realtime implementation of the session contracts in Yanki.Core.</summary>
public static class RealtimeSessionServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="ISessionConnectionCloser"/>. Call after
    /// <see cref="RealtimeServiceCollectionExtensions.AddYankiRealtime(IServiceCollection, Microsoft.Extensions.Configuration.IConfiguration)"/>;
    /// the host does so in <c>Modules.AddModules</c>. The handshake picks the same instance up to close
    /// the race with a session that ends while it authenticates; a host without it has nobody who could
    /// end a session and needs no check.
    /// </summary>
    public static IServiceCollection AddYankiRealtimeSessionCloser(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<RealtimeSessionConnectionCloser>();
        services.TryAddSingleton<ISessionConnectionCloser>(static sp => sp.GetRequiredService<RealtimeSessionConnectionCloser>());
        return services;
    }
}
