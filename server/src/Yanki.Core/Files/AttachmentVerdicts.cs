using Yanki.Core.Domain;

namespace Yanki.Core.Files;

/// <summary>
/// The verdict of the <c>file-check</c> job (<see cref="FileJobs.CheckJobType"/>) for one attachment row, file or
/// thumbnail (plan T8, T13; docs/protocol.md "Dosya mesajı (T10)", "Tarama sonucunun yazımı").
/// </summary>
/// <param name="AttachmentId">The attachment row (its upload's UUIDv7).</param>
/// <param name="State">The final state: <see cref="ScanStatus.Clean"/>, <see cref="ScanStatus.Infected"/>,
/// <see cref="ScanStatus.Failed"/> or <see cref="ScanStatus.Skipped"/>; never <see cref="ScanStatus.Pending"/>.</param>
/// <param name="Detail">Why the state is <see cref="ScanStatus.Failed"/> or <see cref="ScanStatus.Skipped"/>; null otherwise.</param>
/// <param name="Sha256">The whole file's SHA-256 (32 bytes) when the job read the file to the end; null when it did not
/// (a dead-lettered or timed-out job).</param>
/// <param name="ScannedBy">The node id (<c>cluster_nodes.node_id</c>) that reached the verdict.</param>
/// <param name="ScannedAt">When the verdict was reached (the node's <see cref="TimeProvider"/>).</param>
public sealed record AttachmentVerdict(
    Guid AttachmentId,
    ScanStatus State,
    ScanDetail? Detail,
    ReadOnlyMemory<byte>? Sha256,
    string ScannedBy,
    DateTimeOffset ScannedAt);

/// <summary>
/// What a written verdict changed that must reach the conversation's members: a new revision of a message
/// (<c>MessageChanged</c> with the current state and its attachments).
/// </summary>
/// <param name="ConversationId">The message's conversation.</param>
/// <param name="MessageId">The message (message id representation).</param>
/// <param name="Rev">The revision the verdict's write gave the message.</param>
public sealed record VerdictPublication(Guid ConversationId, Guid MessageId, long Rev);

/// <summary>
/// Writes a verdict (called by m4-files-scan; implemented by m4-files-message, which owns the message write path).
/// </summary>
/// <remarks>
/// One transaction, lock order conversations then attachments (plan T10; no path locks a conversation after an
/// attachment): lock the attachment's conversation row, then read the attachment's binding under its row lock; write
/// the attachment row (state, detail, SHA-256, scanned by, scanned at; for a harmful file also its thumbnail's state and
/// the file's <c>has_preview = 0</c>); for a thumbnail that became clean, the parent file's <c>has_preview = 1</c>; and
/// when the file concerned (the row itself, or a thumbnail's parent) is bound to a message that is not deleted and the
/// write changed what the message shows, a new <c>rev</c> of that message, and with it, in the same transaction, the
/// <see cref="FileJobs.VerdictPublishJobType"/> job of that revision. A verdict that changes nothing, an unbound file and
/// a deleted message spend no revision and write no job.
/// </remarks>
public interface IAttachmentVerdictWriter
{
    /// <summary>
    /// Writes <paramref name="verdict"/>. Returns the message revision to publish, or null when there is nothing to
    /// publish (unbound attachment, deleted message, no visible change, or the row is gone). Once this returns, the
    /// publication is guaranteed: its job was committed with the revision and an <c>api</c> node's handler publishes it.
    /// A caller on an <c>api</c> node may also call <see cref="IAttachmentVerdictPublisher.PublishAsync"/> at once, only
    /// to publish earlier; no caller ever needs to enqueue.
    /// </summary>
    Task<VerdictPublication?> WriteAsync(AttachmentVerdict verdict, CancellationToken cancellationToken);
}

/// <summary>
/// Publishes a written verdict's message change to the conversation's members (plan T10 "Yayın"; implemented by
/// m4-files-message). Runs only on a node that takes part in the bus (<c>api</c>). Its guaranteed caller is the handler
/// of the <see cref="FileJobs.VerdictPublishJobType"/> job that <see cref="IAttachmentVerdictWriter.WriteAsync"/> commits
/// with every revision it takes; the scan on an <c>api</c> node may call it directly as well, to publish earlier (a
/// <c>worker</c>-only node does nothing more after the write). The change is read from SQL at publish time; a late or
/// repeated publication is harmless (the client applies a state whose <c>rev</c> is not lower than its stored one, so
/// the same revision again changes nothing; docs/protocol.md "<c>rev</c> kuralı").
/// </summary>
public interface IAttachmentVerdictPublisher
{
    /// <summary>Publishes <paramref name="publication"/>'s message in its current state.</summary>
    Task PublishAsync(VerdictPublication publication, CancellationToken cancellationToken);
}
