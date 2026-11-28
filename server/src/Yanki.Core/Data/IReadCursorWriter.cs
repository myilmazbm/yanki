namespace Yanki.Core.Data;

/// <summary>
/// The read cursor write (docs/protocol.md "Okundu"). Implemented by m2-data; singleton, thread-safe,
/// callable without a DI scope. Transient failures throw <see cref="DataUnavailableException"/>.
/// </summary>
public interface IReadCursorWriter
{
    /// <summary>
    /// One statement: <c>last_read_seq := max(last_read_seq, min(seq, last_seq))</c> for a member; it never
    /// moves back and never passes <c>last_seq</c>. Membership is checked by the same statement. Does not
    /// take the conversation row lock for write.
    /// </summary>
    Task<MarkReadResult> MarkReadAsync(Guid conversationId, Guid userId, long seq, CancellationToken cancellationToken);
}

/// <summary>Outcome of <see cref="IReadCursorWriter.MarkReadAsync"/>.</summary>
public enum MarkReadStatus
{
    /// <summary>The cursor moved forward to <see cref="MarkReadResult.LastReadSeq"/>.</summary>
    Advanced = 0,

    /// <summary>The cursor was already at or past the clamped value; it is <see cref="MarkReadResult.LastReadSeq"/>.</summary>
    Unchanged = 1,

    /// <summary>No such conversation, or not a member.</summary>
    NotMember = 2,
}

/// <summary>Result of <see cref="IReadCursorWriter.MarkReadAsync"/>.</summary>
public sealed record MarkReadResult(MarkReadStatus Status, long LastReadSeq);
