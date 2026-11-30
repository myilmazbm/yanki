using Microsoft.Extensions.DependencyInjection;

namespace Yanki.Data.Teams;

/// <summary>
/// Registration hook of m3-teams' SQL (its folder; called once from <c>AddYankiData</c>, m3-contracts-seams). m3-teams
/// registers its <c>Yanki.Core.Data.ITeamStore</c> implementation here with <c>TryAddSingleton</c>.
/// </summary>
public static class TeamDataRegistration
{
    /// <summary>Adds m3-teams' data services (none yet).</summary>
    public static IServiceCollection AddTeamData(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services;
    }
}
