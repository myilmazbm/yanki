namespace Yanki.Core.Domain;

/// <summary>
/// One call or meeting. The truth of a call is this row and its participants' rows (T1); the media itself is handled
/// by LiveKit. Table <c>calls</c>. Every transition is one guarded update that raises <see cref="Version"/>
/// (<c>Yanki.Core.Calls.ICallStore</c>). The columns M5 added are nullable on purpose (an existing table gains only
/// nullable columns without a default, docs/data-model.md "Göç kuralları"); the store writes every one of them on every
/// row it creates, so no M5 row carries a NULL where this type documents a value.
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1716:Identifiers should not match keywords",
    Justification = "Domain term used across the protocol, the UI and the database schema.")]
public sealed class Call
{
    /// <summary>Clustered primary key, sequential GUID (<c>SequentialGuid.Next()</c>).</summary>
    public Guid Id { get; set; }

    /// <summary>Conversation the call belongs to; null for a meeting opened by a link (T1 c, T9).</summary>
    public Guid? ConversationId { get; set; }

    public CallKind Kind { get; set; }

    public CallState State { get; set; }

    /// <summary>The caller, or the meeting's creator (its first host).</summary>
    public Guid StartedBy { get; set; }

    /// <summary>LiveKit room name: the call's id in its canonical text form (lower case, <c>D</c> format); unique.</summary>
    public string RoomName { get; set; } = string.Empty;

    public DateTime StartedAt { get; set; }

    /// <summary>When the call first became active (a meeting: its start).</summary>
    public DateTime? AnsweredAt { get; set; }

    public DateTime? EndedAt { get; set; }

    /// <summary>Unused since M5 (the first migration's reason code); <see cref="Outcome"/> replaces it. Never written.</summary>
    public string? EndReason { get; set; }

    /// <summary>Peak number of joined participants.</summary>
    public int ParticipantCount { get; set; }

    /// <summary>Unused in M5 (recording is out of scope, plan-v1 §9 v1.1). Never written.</summary>
    public string? RecordingKey { get; set; }

    /// <summary>M5 (T1): raised by every transition of the call or of one of its participants; 1 at creation.</summary>
    public long? Version { get; set; }

    /// <summary>M5 (T1): the instant the ring ends, set by the server; null for a meeting.</summary>
    public DateTime? RingDeadline { get; set; }

    /// <summary>M5 (T3): <see cref="CallOutcome.None"/> while the call lives, written once with the end.</summary>
    public CallOutcome? Outcome { get; set; }

    /// <summary>M5: the client-made request id of the start (idempotent start); unique per <see cref="StartedBy"/>.</summary>
    public Guid? StartRequestId { get; set; }

    /// <summary>M5 (T6): the configured media node the room lives on (1 to 32 of <c>a-z 0-9 -</c>); null until placed.</summary>
    public string? MediaNode { get; set; }

    /// <summary>M5 (T6): the room id LiveKit gave (opaque ASCII, at most 64); null until placed.</summary>
    public string? MediaRoomId { get; set; }

    /// <summary>
    /// M5 (P46): when the placement last changed after the first one (the room made again, P29, or moved, T6); null when it
    /// never changed. Written only by the guarded placement, for the record: since P48 the change marks the seats
    /// (<see cref="CallParticipant.MediaGoneAt"/>) and nothing reads this column.
    /// </summary>
    public DateTime? MediaMovedAt { get; set; }

    /// <summary>M5 (T9): a webinar (only hosts publish); fixed at creation; false for every call that is not a meeting.</summary>
    public bool? Webinar { get; set; }

    /// <summary>
    /// M5 (T9, P4): a link meeting's secret, 32 random bytes, stored as is (a capability, not a password); compared in
    /// constant time, never logged, returned only to people inside the meeting. Null for every other call.
    /// </summary>
    public byte[]? LinkSecret { get; set; }

    /// <summary>M5 (P4): a meeting's optional title, bounded like a group conversation's name.</summary>
    public string? Title { get; set; }

    /// <summary>
    /// M5 (T10): the id of the call card message written into the conversation when the call ended; null until written
    /// (and always for a link meeting, which leaves no card).
    /// </summary>
    public Guid? CardMessageId { get; set; }
}

/// <summary>
/// One participant of one call. Composite key <c>(call_id, user_id)</c>: one row, so one seat, per person per call
/// (T5). Table <c>call_participants</c>. A ringing call has a row for the caller and every person it rings; a meeting
/// has a row only for people who joined at least once.
/// </summary>
public sealed class CallParticipant
{
    public Guid CallId { get; set; }

    public Guid UserId { get; set; }

    public CallParticipantState State { get; set; }

    /// <summary>Unused in M5 (no device ids on the wire, P2; the seat is <see cref="SeatRequestId"/>). Never written.</summary>
    public Guid? DeviceId { get; set; }

    /// <summary>When the row was written: rung (a ringing call) or first joined (a meeting).</summary>
    public DateTime InvitedAt { get; set; }

    /// <summary>The last time the person took the seat.</summary>
    public DateTime? JoinedAt { get; set; }

    public DateTime? LeftAt { get; set; }

    /// <summary>Total connected time in seconds, filled in when the participant leaves.</summary>
    public int? DurationSeconds { get; set; }

    /// <summary>M5 (T9): the role; <see cref="CallParticipantRole.Participant"/> in every ringing call.</summary>
    public CallParticipantRole? Role { get; set; }

    /// <summary>M5 (T5, P2): the client-made request id of the accept or join that holds the seat; null while not seated.</summary>
    public Guid? SeatRequestId { get; set; }

    /// <summary>M5 (P1): the session the seat's request came from; when it ends the server takes the person out.</summary>
    public Guid? SeatSessionId { get; set; }

    /// <summary>M5 (T5): LiveKit's participant session id of the connection that holds the seat (opaque ASCII, at most 64).</summary>
    public string? MediaSessionId { get; set; }

    /// <summary>M5 (T5): the host or co-host who removed the person; set with state <see cref="CallParticipantState.Removed"/>.</summary>
    public Guid? RemovedBy { get; set; }

    /// <summary>M5 (T5): when the person was removed.</summary>
    public DateTime? RemovedAt { get; set; }

    /// <summary>
    /// M5 (P48): while seated, since when the seat has had no media session (its session left, the reconciliation found it
    /// absent, or the call's placement changed); null while its media is there and whenever the row is not seated. In no
    /// index: written by the call's guarded writes, read with the call.
    /// </summary>
    public DateTime? MediaGoneAt { get; set; }
}
