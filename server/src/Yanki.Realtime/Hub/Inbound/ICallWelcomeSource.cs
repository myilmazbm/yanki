namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// M5 (m5-integration; docs/protocol.md "Düzey 5 (T16)"): the one place a node's level-5 <c>Welcome</c> learns what it may
/// say about calls and push. The binary registers it over the call, media and push modules
/// (<c>Yanki.Server.Endpoints.Calls.CallWelcomeRegistration</c>); without it a node announces neither calls nor a key.
/// The realtime module does not reference the push module, hence this seam.
/// </summary>
public interface ICallWelcomeSource
{
    /// <summary>Whether this node announces <c>callsEnabled</c>: the call module runs here and a media node is configured. Fixed for the process.</summary>
    bool CallsAvailable { get; }

    /// <summary>
    /// Whether this node may announce a web push key at all: push is on, a way out exists here and the contact is set
    /// (<c>Yanki:Push:Subject</c>, P23). Fixed for the process; when false no key is read for a <c>Welcome</c>.
    /// </summary>
    bool WebPushOperable { get; }

    /// <summary>The 65-byte VAPID public key to announce now, or null (push not operable, or no key made).</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    ValueTask<byte[]?> GetWebPushPublicKeyAsync(CancellationToken cancellationToken);
}
