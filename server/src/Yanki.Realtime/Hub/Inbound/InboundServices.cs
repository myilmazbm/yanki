using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Identity;
using Yanki.Realtime.Contracts;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// The contracts of other packages the inbound pipeline calls, resolved on first use. Lazily, because a
/// host that runs only the v1 session layer (the realtime test host, a node before every M2 module is
/// registered) must still accept connections: a request that needs a missing contract fails alone
/// (<c>INTERNAL</c>) instead of the whole handler failing to resolve.
/// </summary>
internal sealed class InboundServices(IServiceProvider services)
{
    private readonly Lazy<IHubDelivery?> _delivery = new(services.GetService<IHubDelivery>);
    private readonly Lazy<IChatCommands> _commands = new(services.GetRequiredService<IChatCommands>);
    private readonly Lazy<IAuthz> _authz = new(services.GetRequiredService<IAuthz>);
    private readonly Lazy<IPresenceDirectory> _presence = new(services.GetRequiredService<IPresenceDirectory>);
    private readonly Lazy<IDeliveryReader> _reader = new(services.GetRequiredService<IDeliveryReader>);
    private readonly Lazy<IReplayPausePoints?> _pause = new(services.GetService<IReplayPausePoints>);

    /// <summary>Local delivery; null only while no delivery is registered (then nothing is delivered or replayed).</summary>
    public IHubDelivery? Delivery => _delivery.Value;

    public IChatCommands Commands => _commands.Value;

    public IAuthz Authz => _authz.Value;

    public IPresenceDirectory Presence => _presence.Value;

    public IDeliveryReader Reader => _reader.Value;

    public IReplayPausePoints? PausePoints => _pause.Value;
}
