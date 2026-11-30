using Yanki.Protocol.V1;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;
using Yanki.Realtime.Protocol;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>Which live message stream an event belongs to, for the resume gate.</summary>
internal enum GatedKind
{
    /// <summary>Not a message event (typing, read, membership hint): passes the gate.</summary>
    None = 0,

    /// <summary><c>MessageAppended</c>, bounded by seq.</summary>
    Appended = 1,

    /// <summary><c>MessageChanged</c>, bounded by rev.</summary>
    Changed = 2,
}

/// <summary>
/// The resume gate of one connection (<see cref="IReplayGate"/>; docs/protocol.md "Kapi ve tampon" (resume gate)). While a
/// conversation is held, its live message events wait in a buffer shared by the held conversations; the
/// replay queues its own frames through the gate, and <see cref="Complete"/> releases the buffered events
/// above the replay's bounds, in order, before the gate opens. One lock orders all of it.
/// </summary>
/// <remarks>
/// <para>Delivery reads the number of held conversations without the lock; it is decremented only after a
/// conversation's buffered events were queued, so a delivery that sees zero can never overtake them.</para>
/// <para>Every conversation-scoped <c>ResyncRequired{[C]}</c> opens C's gate: the buffer overflow here, the
/// outbound queue's overflow (through <see cref="IOutboundResyncObserver"/>) and <see cref="Abandon"/>. A
/// conversation opened that way is "lost": no further replay frame and no cursor for it.</para>
/// </remarks>
internal sealed class ReplayGate : IReplayGate, IOutboundResyncObserver
{
    private readonly Lock _lock = new();
    private readonly ClientConnection _connection;
    private readonly Dictionary<Guid, GateState> _states;
    private readonly List<Buffered> _buffer = [];
    private readonly int _capacity;
    private readonly int _roomThreshold;
    private readonly DeliveryMetrics _metrics;
    private readonly Action<ReplayGate> _onDisposed;
    private int _held;
    private bool _disposed;

    public ReplayGate(
        ClientConnection connection,
        IReadOnlyCollection<Guid> conversationIds,
        int bufferCapacity,
        int roomThreshold,
        DeliveryMetrics metrics,
        Action<ReplayGate> onDisposed)
    {
        _connection = connection;
        _capacity = bufferCapacity;
        _roomThreshold = roomThreshold;
        _metrics = metrics;
        _onDisposed = onDisposed;
        _states = new Dictionary<Guid, GateState>(conversationIds.Count);
        foreach (Guid id in conversationIds)
        {
            _states[id] = GateState.Held;
        }

        _held = _states.Count;
    }

    /// <summary>Whether any conversation is still held (read without the lock).</summary>
    public bool IsHolding => Volatile.Read(ref _held) > 0;

    /// <summary>
    /// Called by delivery for every live event of this connection. True when the gate consumed the event
    /// (buffered, or dropped by a buffer overflow that sent <c>ResyncRequired{[C]}</c>); false when the
    /// caller queues it itself.
    /// </summary>
    public bool TryHold(EncodedFrame frame, Guid conversationId, GatedKind kind, long seq, long rev)
    {
        if (kind == GatedKind.None || Volatile.Read(ref _held) == 0)
        {
            return false;
        }

        lock (_lock)
        {
            if (!_states.TryGetValue(conversationId, out GateState state) || state != GateState.Held)
            {
                return false;
            }

            if (_buffer.Count >= _capacity)
            {
                // The overflowing conversation loses its buffered events and this one, and its gate opens.
                _buffer.RemoveAll(b => b.ConversationId == conversationId);
                Lose(conversationId);
                if (_connection.Enqueue(ConversationResync(conversationId), Guid.Empty, ephemeral: false))
                {
                    _metrics.Resync(DeliveryMetrics.Values.ReplayBuffer);
                }
                return true;
            }

            _buffer.Add(new Buffered(conversationId, kind, seq, rev, frame));
            return true;
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> WaitForRoomAsync(CancellationToken cancellationToken) =>
        _connection.WaitForQueueBelowAsync(_roomThreshold, cancellationToken);

    /// <inheritdoc />
    public bool TryEnqueueReplay(Guid conversationId, ServerFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        lock (_lock)
        {
            if (!_states.TryGetValue(conversationId, out GateState state) || state != GateState.Held)
            {
                return false;
            }

            // An overflow inside Enqueue reaches OnConversationResync on this thread (the lock is re-entrant).
            return _connection.Enqueue(frame, conversationId, ephemeral: false)
                && _states[conversationId] == GateState.Held;
        }
    }

    /// <inheritdoc />
    public bool Complete(Guid conversationId, long? throughSeq, long? throughRev)
    {
        lock (_lock)
        {
            if (!_states.TryGetValue(conversationId, out GateState state))
            {
                return false;
            }

            if (state != GateState.Held)
            {
                return state == GateState.Open;
            }

            // Taken out of the buffer first: an overflow while they are queued may clear the buffer (full resync).
            // Opened before queueing, so such an overflow finds nothing of C held to lose; _held is decremented
            // only afterwards (see the remarks).
            Buffered[] released = [.. _buffer.Where(b => b.ConversationId == conversationId && Passes(b, throughSeq, throughRev))];
            _buffer.RemoveAll(b => b.ConversationId == conversationId);
            _states[conversationId] = GateState.Open;
            bool allQueued = true;
            foreach (Buffered buffered in released)
            {
                allQueued &= _connection.EnqueueShared(buffered.Frame, conversationId);
            }

            Interlocked.Decrement(ref _held);

            // A queued frame of C lost to an overflow on the way means the cursor would claim it: report none.
            return allQueued;
        }
    }

    /// <inheritdoc />
    public void Abandon(Guid conversationId)
    {
        lock (_lock)
        {
            if (!_states.TryGetValue(conversationId, out GateState state) || state != GateState.Held)
            {
                return;
            }

            _buffer.RemoveAll(b => b.ConversationId == conversationId);
            Lose(conversationId);
            if (_connection.Enqueue(ConversationResync(conversationId), Guid.Empty, ephemeral: false))
            {
                _metrics.Resync(DeliveryMetrics.Values.ReplayAbandoned);
            }
        }
    }

    /// <inheritdoc />
    public void OnConversationResync(Guid conversationId)
    {
        lock (_lock)
        {
            if (_states.TryGetValue(conversationId, out GateState state) && state == GateState.Held)
            {
                _buffer.RemoveAll(b => b.ConversationId == conversationId);
                Lose(conversationId);
            }
        }
    }

    /// <inheritdoc />
    public void OnFullResync()
    {
        lock (_lock)
        {
            foreach (Guid id in _states.Keys.ToArray())
            {
                if (_states[id] == GateState.Held)
                {
                    Lose(id);
                }
            }

            _buffer.Clear();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_connection.IsClosing)
            {
                _buffer.Clear();
                foreach (Guid id in _states.Keys.ToArray())
                {
                    _states[id] = GateState.Lost;
                }

                Volatile.Write(ref _held, 0);
            }
            else
            {
                foreach (Guid id in _states.Keys.ToArray())
                {
                    if (_states[id] == GateState.Held)
                    {
                        Abandon(id);
                    }
                }
            }
        }

        _onDisposed(this);
    }

    private void Lose(Guid conversationId)
    {
        _states[conversationId] = GateState.Lost;
        Interlocked.Decrement(ref _held);
    }

    private static bool Passes(in Buffered buffered, long? throughSeq, long? throughRev) => buffered.Kind switch
    {
        GatedKind.Appended => throughSeq is not { } seqBound || buffered.Seq > seqBound,
        GatedKind.Changed => throughRev is not { } revBound || buffered.Rev > revBound,
        _ => true,
    };

    private enum GateState
    {
        Held = 0,
        Open = 1,
        Lost = 2,
    }

    private readonly record struct Buffered(Guid ConversationId, GatedKind Kind, long Seq, long Rev, EncodedFrame Frame);

    /// <summary><c>ResyncRequired{conversationIds:[C]}</c> (its id from <see cref="ServerFrames"/>, the process's single UUIDv7 source).</summary>
    private static ServerFrame ConversationResync(Guid conversationId) =>
        ServerFrames.ResyncRequired(full: false, [conversationId.ToString("D")]);
}
