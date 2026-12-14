using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Push;
using Yanki.Push.Sender;

namespace Yanki.Push;

/// <summary>How an inner node gets a push out.</summary>
public enum PushRoute
{
    /// <summary>Push is off (<c>Yanki:Push:Enabled</c> false, K4): nothing leaves the node.</summary>
    Off = 0,

    /// <summary>Through the relay in the DMZ: the registered <see cref="IPushTransport"/> (m5-push-relay's client).</summary>
    Relay = 1,

    /// <summary>Straight to the push services (<c>Yanki:Push:DirectSend</c>): <see cref="DirectPushTransport"/>.</summary>
    Direct = 2,

    /// <summary>Push is on, but no way out exists on this node (no relay client registered): push is not operable.</summary>
    None = 3,
}

/// <summary>
/// M5 (T15 c, e; K4): picks the one transport the settings name, and says whether push can work on this node. The
/// relay's client is m5-push-relay's (registered by it as <see cref="IPushTransport"/>); the direct sender is this
/// package's and is used only behind <c>Yanki:Push:DirectSend</c>; tests register <see cref="FakePushService"/> as the
/// <see cref="IPushTransport"/>. With push off <see cref="Resolve"/> returns null and builds nothing.
/// </summary>
public sealed class PushTransportResolver(IOptions<PushOptions> options, IServiceProvider services)
{
    /// <summary>The route the settings and the registrations give.</summary>
    public PushRoute Route
    {
        get
        {
            PushOptions value = options.Value;
            if (!value.Enabled)
            {
                return PushRoute.Off;
            }

            if (value.DirectSend)
            {
                return PushRoute.Direct;
            }

            return services.GetService<IServiceProviderIsService>()?.IsService(typeof(IPushTransport)) == true ? PushRoute.Relay : PushRoute.None;
        }
    }

    /// <summary>
    /// The VAPID contact (P23): <c>Yanki:Push:Subject</c> when it is usable, else null, and push is then not operable (the
    /// sender sends nothing, the key is not announced, doctor says what is missing). Never the server's own address.
    /// </summary>
    public string? Subject => PushOptions.IsSubject(options.Value.Subject) ? options.Value.Subject : null;

    /// <summary>The transport to send with, or null when push is off or no transport exists.</summary>
    public IPushTransport? Resolve() => Route switch
    {
        PushRoute.Direct => services.GetRequiredService<DirectPushTransport>(),
        PushRoute.Relay => services.GetService<IPushTransport>(),
        _ => null,
    };
}

/// <summary>
/// M5 (T15 e): what this node tells clients about push, for the announcement at connection open (m5-calls writes
/// <c>Welcome.limits.webPushPublicKey</c> from <see cref="GetAnnouncedPublicKeyAsync"/>): the server's public key only
/// when push is on, a transport exists, the contact is set (<c>Yanki:Push:Subject</c>, P23) and a key was made; otherwise
/// null, and a web client does not subscribe (and drops a subscription it has). Reads no secret.
/// </summary>
public sealed class PushAvailability(PushTransportResolver transports, IWebPushKeyStore keys)
{
    /// <summary>The route (<see cref="PushRoute.Off"/> when push is off).</summary>
    public PushRoute Route => transports.Route;

    /// <summary>Whether subscriptions are accepted (push on); the endpoints answer <c>409 push_disabled</c> otherwise.</summary>
    public bool Enabled => transports.Route != PushRoute.Off;

    /// <summary>
    /// Whether push can work on this node, the key aside: push is on, a way out exists (the relay's client or direct
    /// sending) and the contact is set (P23). The announcement asks this before it reads a key (m5-integration).
    /// </summary>
    public bool Operable => transports.Route is PushRoute.Relay or PushRoute.Direct && transports.Subject is not null;

    /// <summary>The 65-byte public key to announce, or null when push does not work on this node.</summary>
    public async ValueTask<byte[]?> GetAnnouncedPublicKeyAsync(CancellationToken cancellationToken)
    {
        if (!Operable)
        {
            return null;
        }

        return await keys.GetPublicKeyAsync(cancellationToken) is { Length: PushContract.VapidPublicKeyBytes } key ? key : null;
    }
}
