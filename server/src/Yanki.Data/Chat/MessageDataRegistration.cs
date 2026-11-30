using Microsoft.Extensions.DependencyInjection;

namespace Yanki.Data.Chat;

/// <summary>
/// Registration hook of m3-message-data (its folder; called once from <c>AddYankiData</c>, m3-contracts-seams). The M3
/// members of <c>IChatMessageWriter</c> and <c>IConversationReader</c> are implemented on the existing SQL classes, which
/// <c>AddYankiData</c> registers; anything new the package needs is registered here.
/// </summary>
public static class MessageDataRegistration
{
    /// <summary>Adds m3-message-data's services (none yet).</summary>
    public static IServiceCollection AddMessageData(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services;
    }
}
