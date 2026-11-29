using Yanki.Protocol.V1;

namespace Yanki.Realtime.Contracts;

/// <summary>
/// The inbound pipeline plugged into the connection's read loop (plan T7, T8). The read loop
/// (<c>Connections.RealtimeConnectionHandler</c>, m2-hub-delivery) keeps the transport, the handshake
/// (credential, authenticator, session check, connection budget), Ping/Pong, Bye and the
/// unknown-body answer; everything else is this handler's (m2-hub-inbound, <c>Hub/Inbound/**</c>).
/// Singleton.
/// </summary>
/// <remarks>
/// Calls for one connection never overlap: they come from that connection's read loop, in order. Calls
/// for different connections run concurrently.
/// </remarks>
public interface IInboundFrameHandler
{
    /// <summary>
    /// Called by the read loop when a <c>Hello</c> arrives, before the authenticator runs; the returned
    /// handle is disposed once <see cref="OnAuthenticatedAsync"/> returned or the handshake failed. This is
    /// where the node-wide Hello concurrency limit (<c>RealtimeOptions.HelloMaxConcurrent</c>, T8) waits: a
    /// Hello beyond it is only delayed. The Hello timeout does not run while waiting (it covers receiving
    /// the frame only).
    /// </summary>
    ValueTask<IDisposable> EnterHandshakeAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The handshake succeeded: the principal is attached, the connection is indexed by session and user
    /// (for the connection budget and revocation only) and the session is live. The connection is not yet a
    /// target of live delivery. Before this call returns, and without awaiting anything in between, it must:
    /// (1) queue <c>Welcome</c> on <paramref name="connection"/> (with <c>Welcome.limits</c> from
    /// <c>ChatOptions</c> and <c>RealtimeOptions</c>); (2) call <see cref="IHubDelivery.ActivateLive"/> once,
    /// with the canonical <c>since ∪ sinceRev</c> keys the replay will plan (empty when nothing is
    /// replayed). The read loop then enforces the per-user connection budget and resumes reading. Only the
    /// SQL part of the replay of <paramref name="hello"/> (the plan read and its pages) runs after the
    /// return and must not keep this call from returning (T8: the read loop never waits for SQL).
    /// </summary>
    ValueTask OnAuthenticatedAsync(IRealtimeConnection connection, Hello hello, CancellationToken cancellationToken);

    /// <summary>
    /// A frame after <c>Welcome</c> whose body is neither <c>Hello</c>, <c>Ping</c> nor <c>Bye</c>.
    /// Returns false when the body is unknown to this node; the read loop then answers
    /// <c>Error{INVALID_FRAME}</c> and stays open, as in v1. Requests that need SQL go to the
    /// per-connection queue; the call returns without waiting for them (T7). <paramref name="cancellationToken"/>
    /// ends with the connection.
    /// </summary>
    ValueTask<bool> HandleAsync(IRealtimeConnection connection, ClientFrame frame, CancellationToken cancellationToken);

    /// <summary>The connection's read loop ended (any reason). Releases per-connection state. Idempotent; never throws.</summary>
    void OnClosed(IRealtimeConnection connection);
}
