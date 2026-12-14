namespace Yanki.Push;

/// <summary>
/// M5 (T15 a, P22): what the push rule needs to know about connections, answered on the <c>api</c> node that runs the rule.
/// Implemented in the binary's composition over the realtime module (<c>Yanki.Server.Endpoints.Push.RealtimePushPresence</c>:
/// the presence directory and the connection registry); this project cannot see them.
/// </summary>
/// <remarks>
/// <para><b>How the rule gets a cluster-wide answer.</b> Every <c>api</c> node holds, for every live peer incarnation, the
/// users online and (since P22) the sessions connected there: the mesh's <c>NodePresence</c>, a full snapshot after each
/// handshake and a delta per change, the session's first connection to a node and its last disconnection from it in the
/// same frame as the user's transition. Both questions cost a few dictionary look-ups and no request. So a device whose
/// session has a live connection to any <c>api</c> node gets no push of any kind (docs/protocol.md "Push kuralı", rule 2),
/// and its person's other devices wait <c>PushContract.OtherDeviceDelay</c> for a message.</para>
/// <para><b>Upgrade.</b> A peer of a build before P22 sends no sessions: a session connected only to such a node is "not
/// connected" here, so it is treated like any other device of a connected person (a message waits the ten seconds and goes
/// if still unread; a ring and a missed call go at once). This lasts only while builds are mixed.</para>
/// <para><b>Stale answers.</b> The answer is as fresh as the mesh. A session moving from one node to another is briefly
/// connected on both or on neither (the client's reconnect): a decision in that gap pushes. When a node dies without
/// <c>NodeBye</c>, its peers keep its users and sessions until they see it gone (its row drops out of <c>cluster_nodes</c>,
/// <c>Yanki:Cluster:NodeAliveWindowMs</c> plus one refresh, about 20 s by default; a restart under the same name replaces
/// them at once): a push decided in that time for a session that was there is withheld as connected; the device's client
/// reconnects elsewhere and reads what it missed. A partition (a peer alive but unreachable) keeps the peer's last lists
/// until the link is back and its snapshot replaces them.</para>
/// </remarks>
public interface IPushPresence
{
    /// <summary>Whether any device of <paramref name="userId"/> has an authenticated connection on any live <c>api</c> node.</summary>
    bool IsUserOnline(Guid userId);

    /// <summary>Whether <paramref name="sessionId"/> has an authenticated connection on this node or on any live <c>api</c> peer.</summary>
    bool IsSessionConnected(Guid sessionId);
}
