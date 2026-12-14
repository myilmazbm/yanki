using Yanki.Protocol.V1;
using Yanki.Push;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Contracts;

namespace Yanki.Server.Endpoints.Push;

/// <summary>
/// M5 (T15 a, P22): <see cref="IPushPresence"/> over the realtime module of this node: the presence directory's cluster-wide
/// answers (this node's live connections and the mesh's <c>NodePresence</c> of every live peer) and, for this node, the
/// connection registry too (a connection authenticated but not yet live counts). Reads only. Resolved only on the
/// <c>api</c> node that runs the push rule.
/// </summary>
internal sealed class RealtimePushPresence(IPresenceDirectory presence, IConnectionRegistry connections) : IPushPresence
{
    /// <inheritdoc />
    public bool IsUserOnline(Guid userId) => presence.GetStatus(userId) == PresenceStatus.Online;

    /// <inheritdoc />
    public bool IsSessionConnected(Guid sessionId) =>
        presence.IsSessionConnected(sessionId) || connections.GetBySession(sessionId).Count > 0;
}
