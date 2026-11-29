using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;

namespace Yanki.Core.Chat;

/// <summary>
/// Registration of the chat business rules (m2-chat owns this file and the folder). Called once from
/// <c>Modules.AddModules</c>. m2-chat registers here, with <c>TryAdd*</c> so tests can pre-register fakes:
/// <c>Yanki.Core.Conversations.IChatCommands</c> and its own services (buckets, budgets). Data interfaces
/// come from <c>AddYankiData</c>; <c>IChatEventSink</c> and <c>IConversationMembership</c> from
/// <c>AddYankiRealtime</c>; the conversation-scoped <c>IAuthz</c> from <c>AddYankiIdentity</c>.
/// </summary>
public static class ChatServiceCollectionExtensions
{
    /// <summary>Adds the chat module.</summary>
    public static IServiceCollection AddYankiChat(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddYankiChatOptions(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ChatBudgets>();

        // Type registrations, so start-up validation (ValidateOnBuild in Development) sees every dependency:
        // the data interfaces (AddYankiData) and the hub seams (AddYankiRealtime) are registered by every host
        // that adds this module.
        services.TryAddSingleton<IChatCommands, ChatCommands>();
        services.TryAddSingleton<ConversationCommands>();
        return services;
    }
}
