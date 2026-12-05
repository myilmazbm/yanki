using Yanki.Core.Conversations;
using Yanki.Core.Files;
using Yanki.Data.Chat;

namespace Yanki.Server.FileMessages;

/// <summary>
/// M4 (T10 "Yayın"; docs/protocol.md "Tarama sonucunun yazımı"): publishes a written verdict's message change. The
/// message is read from SQL now, in its current state with the <c>members_rev</c> of the same statement, and handed to
/// the hub's event sink as a <see cref="MessageChangedEvent"/> (local delivery and the mesh). A later change of the same
/// message (a higher rev) is published as it is: the clients' rev rule keeps the highest. A message that is gone
/// publishes nothing. Runs on a node that takes part in the bus only (the sink is the hub's).
/// </summary>
internal sealed class AttachmentVerdictPublisher(SqlAttachmentVerdictWriter store, IChatEventSink events) : IAttachmentVerdictPublisher
{
    /// <inheritdoc />
    public async Task PublishAsync(VerdictPublication publication, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publication);
        if (await store.ReadPublishedAsync(publication, cancellationToken) is not { } read)
        {
            return;
        }

        // As every write path: once the state is read, the event is announced even if the caller is cancelled now.
        await events.PublishAsync(new MessageChangedEvent(read.Message, read.MembersRev), CancellationToken.None);
    }
}
