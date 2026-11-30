using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Data;
using Yanki.Core.Teams;

namespace Yanki.Data.Teams;

/// <summary>
/// Registration hook of m3-teams' SQL (its folder; called once from <c>AddYankiData</c>, m3-contracts-seams): one
/// <see cref="SqlTeamStore"/> behind <see cref="ITeamStore"/>, <see cref="ITeamAccessReader"/> and
/// <see cref="ITeamModerationStore"/>, with <c>TryAdd*</c> so tests can pre-register fakes.
/// </summary>
public static class TeamDataRegistration
{
    /// <summary>Adds m3-teams' data services.</summary>
    public static IServiceCollection AddTeamData(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<SqlTeamStore>();
        services.TryAddSingleton<ITeamStore>(static sp => sp.GetRequiredService<SqlTeamStore>());
        services.TryAddSingleton<ITeamAccessReader>(static sp => sp.GetRequiredService<SqlTeamStore>());
        services.TryAddSingleton<ITeamModerationStore>(static sp => sp.GetRequiredService<SqlTeamStore>());
        return services;
    }
}
