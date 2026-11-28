using Yanki.Protocol.V1;

namespace Yanki.Realtime.Contracts;

/// <summary>
/// What the inbound pipeline asks of local delivery (m2-hub-delivery implements; m2-hub-inbound calls):
/// focus state, typing fan-out and the replay gate. Singleton, thread-safe, never blocks except where a
/// method says so.
/// </summary>
public interface IHubDelivery
{
    /// <summary>
    /// Replaces the connection's focus set (empty clears it). The caller has checked the count
    /// (<c>RealtimeOptions.MaxFocus</c>) and authorized every conversation (<c>IAuthz</c>,
    /// <c>ConversationAction.Read</c>). From here on delivery owns the set: it re-validates it on every
    /// membership hint for those conversations and at least every <c>FocusRevalidateIntervalMs</c>, and
    /// silently removes a conversation the user is no longer a member of (T5).
    /// </summary>
    void SetFocus(IRealtimeConnection connection, IReadOnlyCollection<Guid> conversationIds);

    /// <summary>Whether <paramref name="conversationId"/> is in the connection's authorized focus set now.</summary>
    bool IsFocused(IRealtimeConnection connection, Guid conversationId);

    /// <summary>
    /// Fans an accepted <c>Typing</c> out (the caller checked focus and the per-connection rate):
    /// <c>TypingIndicator{conversationId, userId}</c>, ephemeral, to every local connection focused on the
    /// conversation whose user is a member per the member cache, except the typing user's own connections;
    /// and to the mesh (<c>EVENT_KIND_TYPING</c>). A receiving node drops it when its cache does not hold the
    /// typing user as a member.
    /// </summary>
    void PublishTyping(IRealtimeConnection connection, Guid conversationId);

    /// <summary>
    /// Opens the resume gate of a connection for the conversations its replay will read (T8; docs/protocol.md
    /// "Kapı ve tampon"). From now until <see cref="IReplayGate.Complete"/> or <see cref="IReplayGate.Abandon"/>
    /// for a conversation, its live message events (<c>MessageAppended</c>, <c>MessageChanged</c>) for this
    /// connection wait in a buffer shared by the gate's conversations (<c>ReplayLiveBufferCapacity</c>);
    /// typing, read and membership hints pass. One gate per connection at a time.
    /// </summary>
    IReplayGate OpenReplayGate(IRealtimeConnection connection, IReadOnlyCollection<Guid> conversationIds);
}

/// <summary>
/// The resume gate of one connection. Thread-safe: live delivery and the replay call it concurrently; every
/// method is atomic with respect to the buffer, so no frame of a conversation can slip between its last
/// replay frame and the release of its buffered events.
/// </summary>
/// <remarks>
/// Disposing releases every conversation still held as if <see cref="Abandon"/> had been called for it,
/// except when the connection is closing (then the buffers are just dropped). The replay disposes the gate
/// after <c>ReplayComplete</c> is queued, or when it stops early.
/// </remarks>
public interface IReplayGate : IDisposable
{
    /// <summary>
    /// Waits until the connection's outbound queue is below <c>RealtimeOptions.ReplayQueueThreshold</c>
    /// (half the queue, T8). Returns false when the connection is closing; the replay then stops.
    /// </summary>
    ValueTask<bool> WaitForRoomAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Queues one replay frame (<c>MessageAppended</c> or <c>MessageChanged</c> with <c>path: REPLAY</c>) of
    /// <paramref name="conversationId"/>. Returns false, queueing nothing, when the conversation's gate is no
    /// longer held (its buffer overflowed and delivery sent <c>ResyncRequired{[C]}</c>) or the connection is
    /// closing: the replay of that conversation stops and it gets no cursor.
    /// </summary>
    bool TryEnqueueReplay(Guid conversationId, ServerFrame frame);

    /// <summary>
    /// The conversation's replay is done up to its bounds. Releases its buffered live events in order:
    /// <c>MessageAppended</c> with <c>seq &gt; throughSeq</c> and <c>MessageChanged</c> with
    /// <c>rev &gt; throughRev</c>; a null bound means that stream was not replayed and all its buffered events
    /// pass. The rest is dropped (the replay had them). Then opens the gate: later live events are delivered
    /// without waiting. Returns false when the gate was already lost to an overflow (no cursor for it).
    /// </summary>
    bool Complete(Guid conversationId, long? throughSeq, long? throughRev);

    /// <summary>
    /// Gives the conversation up (a read failed, or the user stopped being a member mid-replay): queues
    /// <c>ResyncRequired{conversationIds: [C]}</c>, drops its buffered events and opens its gate, atomically.
    /// No-op when the gate was already lost or completed.
    /// </summary>
    void Abandon(Guid conversationId);
}
