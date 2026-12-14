namespace Yanki.Push;

/// <summary>
/// M5 (T15 a): what the push rule needs to know about connections, answered on the <c>api</c> node that runs the rule.
/// Implemented in the binary's composition over the realtime module (<c>Yanki.Server.Endpoints.Push.RealtimePushPresence</c>:
/// the presence directory and the connection registry); this project cannot see them.
/// </summary>
/// <remarks>
/// <para><b>How the rule gets a cluster-wide answer.</b> "Is a device of this person connected" is the presence directory's
/// cluster-wide status: every <c>api</c> node holds the user ids online on every live peer (the mesh's
/// <c>NodePresence</c>, a full snapshot after each handshake and a delta per change), so the answer costs one dictionary
/// look-up and no request. "Is <i>this</i> device connected" is exact only for sessions connected to the node that runs
/// the rule (its connection registry); the mesh carries no session ids. A subscription whose session is connected to
/// another node is therefore treated like any other device of a connected person: it waits
/// <c>PushContract.OtherDeviceDelay</c> and gets nothing if the message was read meanwhile.</para>
/// <para><b>Known gap (open for the lead; docs/protocol.md "Push kuralı", rule 2).</b> The rule says no push goes to a
/// device with an authenticated connection on <i>any</i> api node. With more than one api node this holds only for
/// sessions connected to the rule's node: a session connected elsewhere gets a ring and a missed call pushed at once
/// (they are not delayed), and a message still unread after the ten seconds. Closing it needs either the online session
/// ids in the mesh's <c>NodePresence</c> (a frozen proto) or a per-session connected marker the rule can read.</para>
/// <para><b>Stale answers.</b> When the node that holds a person's connections restarts, its peers drop its users at
/// once (the link closes) and the person counts as offline until their clients reconnect elsewhere and that node's
/// presence delta arrives (the clients' reconnect backoff, a few seconds): a message in that window is pushed without the
/// delay. A link that is down but not yet detected keeps a departed person online until the link's heartbeat times out:
/// their pushes wait the ten seconds, and a read in that time still cancels them.</para>
/// </remarks>
public interface IPushPresence
{
    /// <summary>Whether any device of <paramref name="userId"/> has an authenticated connection on any live <c>api</c> node.</summary>
    bool IsUserOnline(Guid userId);

    /// <summary>Whether <paramref name="sessionId"/> has an authenticated connection on this node.</summary>
    bool IsSessionConnectedHere(Guid sessionId);
}
