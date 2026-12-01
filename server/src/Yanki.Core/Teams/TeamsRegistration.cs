using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Configuration;
using Yanki.Core.Data;

namespace Yanki.Core.Teams;

/// <summary>
/// Registration of the team and channel use cases (m3-teams owns this file and the folder). Called once from
/// <c>Modules.AddModules</c> (m3-contracts-seams). Registers, with <c>TryAdd*</c> so tests can pre-register fakes,
/// <see cref="TeamCommands"/>, <see cref="TeamManagementBudget"/> and <see cref="ITeamModeration"/>. Their SQL
/// (<see cref="ITeamStore"/>, <see cref="ITeamAccessReader"/>, <see cref="ITeamModerationStore"/>) comes from
/// <c>AddYankiData</c>; <c>IChatEventSink</c> and <c>IConversationMembership</c> from <c>AddYankiRealtime</c>;
/// <c>IAuthz</c> from <c>AddYankiIdentity</c>; <c>ChatBudgets</c> from <c>AddYankiChat</c>.
/// </summary>
public static class TeamsRegistration
{
    /// <summary>Adds the teams module (binds <c>Yanki:Teams</c>).</summary>
    public static IServiceCollection AddYankiTeams(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddYankiTeamsOptions(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<TeamManagementBudget>();
        services.TryAddSingleton<TeamCommands>();
        services.TryAddSingleton<ITeamModeration, TeamModeration>();
        return services;
    }
}
