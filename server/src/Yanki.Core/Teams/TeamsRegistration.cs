using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Configuration;

namespace Yanki.Core.Teams;

/// <summary>
/// Registration of the team and channel use cases (m3-teams owns this file and the folder). Called once from
/// <c>Modules.AddModules</c> (m3-contracts-seams). m3-teams registers its use cases and
/// <c>Yanki.Core.Data.ITeamModeration</c> here with <c>TryAdd*</c>.
/// </summary>
public static class TeamsRegistration
{
    /// <summary>Adds the teams module (binds <c>Yanki:Teams</c>).</summary>
    public static IServiceCollection AddYankiTeams(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddYankiTeamsOptions(configuration);
        return services;
    }
}
