using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Hosting;
using Yanki.Core.Identity;
using Yanki.Core.Operations;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;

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
    private readonly Lazy<IConversationMembership?> _memberships = new(services.GetService<IConversationMembership>);
    private readonly Lazy<IPresenceDirectory> _presence = new(services.GetRequiredService<IPresenceDirectory>);
    private readonly Lazy<IDeliveryReader> _reader = new(services.GetRequiredService<IDeliveryReader>);
    private readonly Lazy<IReplayPausePoints?> _pause = new(services.GetService<IReplayPausePoints>);
    private readonly Lazy<CatchUpAdmission?> _admission = new(services.GetService<CatchUpAdmission>);
    private readonly Lazy<NodeFeatureLevel> _featureLevel = new(() => services.GetService<NodeFeatureLevel>() ?? new NodeFeatureLevel(NodeFeatureLevel.Current));
    private readonly Lazy<DeliveryMetrics?> _deliveryMetrics = new(services.GetService<DeliveryMetrics>);
    private readonly Lazy<bool> _lossAudit = new(() => services.GetService<ILossAuditRecorder>()?.Enabled ?? false);
    private readonly Lazy<IWelcomeFileLimits?> _fileLimits = new(services.GetService<IWelcomeFileLimits>);

    /// <summary>Local delivery; null only while no delivery is registered (then nothing is delivered or replayed).</summary>
    public IHubDelivery? Delivery => _delivery.Value;

    public IChatCommands Commands => _commands.Value;

    public IAuthz Authz => _authz.Value;

    public IPresenceDirectory Presence => _presence.Value;

    /// <summary>
    /// M3 (m3-wave): the member-list cache the authorization reads, used only to tell whether a check of the over-budget
    /// path will load from SQL (<see cref="IConversationMembership.TryGetCached"/>); null on a host that registered none.
    /// </summary>
    public IConversationMembership? Memberships => _memberships.Value;

    public IDeliveryReader Reader => _reader.Value;

    public IReplayPausePoints? PausePoints => _pause.Value;

    /// <summary>M3 (m3-wave): the node's catch-up admission, shared with the HTTP catch-up reads; null on a host that registered none.</summary>
    public CatchUpAdmission? CatchUpAdmission => _admission.Value;

    /// <summary>
    /// M3 (P1, P19 b): the level this node announces in <c>Welcome</c>; <see cref="NodeFeatureLevel.Current"/> when the
    /// host registered none. It gates the announcement only, never a request.
    /// </summary>
    public NodeFeatureLevel FeatureLevel => _featureLevel.Value;

    /// <summary>
    /// The delivery instruments, where the inbound paths count the <c>ResyncRequired</c> frames they send (P14 a: one
    /// instrument, every path); null on a host without delivery.
    /// </summary>
    public DeliveryMetrics? DeliveryMetrics => _deliveryMetrics.Value;

    /// <summary>
    /// M3 (T12, P17 c): whether this node runs the loss audit, announced in <c>Welcome.limits.loss_audit_enabled</c>.
    /// Read from the recorder the rest of the node uses (<see cref="ILossAuditRecorder.Enabled"/>, constant for the
    /// process, <c>Yanki:Operations:LossAuditEnabled</c>), once; false on a host that registered none.
    /// </summary>
    public bool LossAuditEnabled => _lossAudit.Value;

    /// <summary>
    /// M4 (docs/protocol.md "Düzey 4 (T14)"): the file policy a node announcing level 4 puts into <c>Welcome.limits</c>;
    /// null on a host that registered none (it then announces the contract's defaults).
    /// </summary>
    public IWelcomeFileLimits? FileLimits => _fileLimits.Value;
}
