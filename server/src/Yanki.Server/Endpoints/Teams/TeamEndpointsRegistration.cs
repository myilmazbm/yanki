using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Yanki.Server.Endpoints.Teams;

/// <summary>
/// Services of the team and channel endpoints. Called once from <c>Modules.AddModules</c> (m3-contracts-seams); m3-teams
/// owns the body and registers its handler services here (with <c>TryAdd*</c>, so tests can pre-register fakes).
/// </summary>
public static class TeamEndpointsRegistration
{
    /// <summary>Registers <see cref="TeamEndpointServices"/>.</summary>
    public static IServiceCollection AddYankiTeamEndpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(static sp => ActivatorUtilities.CreateInstance<TeamEndpointServices>(sp));
        return services;
    }
}
