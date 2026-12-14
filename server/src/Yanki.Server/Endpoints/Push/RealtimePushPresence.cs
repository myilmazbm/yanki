using Yanki.Protocol.V1;
using Yanki.Push;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Contracts;

namespace Yanki.Server.Endpoints.Push;

/// <summary>
/// M5 (T15 a): <see cref="IPushPresence"/> over the realtime module of this node: the presence directory's cluster-wide
/// status (built from the mesh's <c>NodePresence</c>) and the connection registry's sessions. Reads only; the presence
/// and connection code are unchanged. Resolved only on the <c>api</c> node that runs the push rule.
/// </summary>
internal sealed class RealtimePushPresence(IPresenceDirectory presence, IConnectionRegistry connections) : IPushPresence
{
    /// <inheritdoc />
    public bool IsUserOnline(Guid userId) => presence.GetStatus(userId) == PresenceStatus.Online;

    /// <inheritdoc />
    public bool IsSessionConnectedHere(Guid sessionId) => connections.GetBySession(sessionId).Count > 0;
}
