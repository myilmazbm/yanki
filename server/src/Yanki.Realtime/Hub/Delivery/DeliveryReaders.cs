using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Data;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>
/// The data layer's readers (m2-data), resolved on first use. The realtime module is also hosted without the
/// data module (its own test host, which exercises the handshake only); resolving lazily keeps such a host
/// starting, and the first delivery that needs SQL there fails loudly instead.
/// </summary>
internal sealed class DeliveryReaders(IServiceProvider services)
{
    private IConversationReader? _conversations;
    private IDeliveryReader? _delivery;

    /// <summary>The member list reader.</summary>
    public IConversationReader Conversations =>
        _conversations ??= services.GetRequiredService<IConversationReader>();

    /// <summary>The gap-fill and catch-up reader.</summary>
    public IDeliveryReader Delivery =>
        _delivery ??= services.GetRequiredService<IDeliveryReader>();
}
