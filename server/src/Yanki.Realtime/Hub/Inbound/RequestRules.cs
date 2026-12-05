using System.Text;
using System.Text.Json;
using Yanki.Core.Conversations;
using Yanki.Core.Files;
using Yanki.Protocol.V1;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Protocol;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// The frame and size checks of the requests (docs/protocol.md "Gönderim" steps 1 and 2, "Kimlikler ve
/// sayılar"; M3: "Gönderim (M3)", "Düzenleme", "Reaksiyon" steps 1 and 2). Pure functions; no I/O.
/// </summary>
internal static class RequestRules
{
    private const int SmallListLength = 32;

    /// <summary>
    /// A client id: the canonical 8-4-4-4-12 form, any case, not the zero UUID. Anything else is
    /// <c>INVALID_FRAME</c>.
    /// </summary>
    public static bool TryParseId(string value, out Guid id) =>
        Guid.TryParseExact(value, "D", out id) && id != Guid.Empty;

    /// <summary>Every item an id; false on the first one that is not.</summary>
    public static bool TryParseIds(IReadOnlyList<string> values, out List<Guid> distinct)
    {
        distinct = new List<Guid>(values.Count);
        var seen = new HashSet<Guid>();
        foreach (string value in values)
        {
            if (!TryParseId(value, out Guid id))
            {
                return false;
            }

            if (seen.Add(id))
            {
                distinct.Add(id);
            }
        }

        return true;
    }

    /// <summary>
    /// M3 step 1 of a mention list (docs/protocol.md "Gönderim (M3)"): every user id valid and none repeated, compared
    /// in canonical form. Null for no list; <paramref name="list"/> is null when the list mentions nobody (no ids, no
    /// <c>everyone</c>), so such a request runs as an M2 one. False on the first invalid or repeated id.
    /// </summary>
    public static bool TryParseMentions(Mentions? mentions, out MessageMentions? list)
    {
        list = null;
        if (mentions is null)
        {
            return true;
        }

        int count = mentions.UserIds.Count;
        if (count == 0)
        {
            list = mentions.Everyone ? new MessageMentions([], Everyone: true) : null;
            return true;
        }

        // The duplicate check runs before the size check (step 1 before step 2), so a long list must not cost a
        // quadratic scan.
        var ids = new Guid[count];
        HashSet<Guid>? seen = count > SmallListLength ? new HashSet<Guid>(count) : null;
        for (int i = 0; i < count; i++)
        {
            if (!TryParseId(mentions.UserIds[i], out ids[i])
                || (seen is null ? Array.IndexOf(ids, ids[i], 0, i) >= 0 : !seen.Add(ids[i])))
            {
                return false;
            }
        }

        list = new MessageMentions(ids, mentions.Everyone);
        return true;
    }

    /// <summary>
    /// M4 step 1 of the attachment ids (docs/protocol.md "Gönderim (M4)"): every id valid, none repeated (compared in
    /// canonical form), at most <see cref="FileContract.MaxAttachmentsPerMessage"/>. <paramref name="list"/> is null for an
    /// empty list (a send without attachments). False on the first invalid or repeated id, or on a longer list.
    /// </summary>
    public static bool TryParseAttachmentIds(IReadOnlyList<string> ids, out IReadOnlyList<Guid>? list)
    {
        list = null;
        int count = ids.Count;
        if (count == 0)
        {
            return true;
        }

        if (count > FileContract.MaxAttachmentsPerMessage)
        {
            return false;
        }

        var parsed = new Guid[count];
        for (int i = 0; i < count; i++)
        {
            if (!TryParseId(ids[i], out parsed[i]) || Array.IndexOf(parsed, parsed[i], 0, i) >= 0)
            {
                return false;
            }
        }

        list = parsed;
        return true;
    }

    /// <summary><c>metadata</c> is empty or a JSON object.</summary>
    public static bool IsMetadataWellFormed(string metadata)
    {
        if (metadata.Length == 0)
        {
            return true;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(metadata);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether a new message, as any recipient will receive it (<c>MessageAppended</c>, live or read back from SQL with
    /// its thread summary, or a later <c>MessageChanged</c>, with the largest ids, numbers and times), fits in
    /// <paramref name="maxFrameBytes"/> (docs/protocol.md "Gönderim" step 2: the server accepts no message it cannot
    /// deliver in one frame). The bound is <see cref="MessageStateSize"/>'s: its envelope, the mention list the request
    /// carries and six bytes per UTF-16 unit; only a message close to the limit is encoded once to measure it exactly.
    /// A reaction summary is not counted: a reaction checks its own fit under the lock ("Reaksiyon" step 8). M4 ("Gönderim
    /// (M4)" step 2): a file message adds <see cref="MessageStateSize.AttachmentListBytes"/> of its attachment count, the
    /// attachments at their worst (the send knows only their ids), to both the bound and the exact measure.
    /// </summary>
    public static bool FitsInOneFrame(string body, string metadata, int mentionCount, bool everyone, bool reply, int maxFrameBytes, int attachmentCount = 0)
    {
        long attachmentBytes = MessageStateSize.AttachmentListBytes(attachmentCount);
        long upperBound = MessageStateSize.EnvelopeBytes
            + (mentionCount > 0 || everyone ? MessageStateSize.MentionListBytes(mentionCount) : 0)
            + ((long)MessageStateSize.MaxEscapedBytesPerUnit * (body.Length + metadata.Length))
            + attachmentBytes;
        if (upperBound <= maxFrameBytes)
        {
            return true;
        }

        DateTime latest = new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc).AddTicks(9_999_999);
        MessageMentions? mentions = mentionCount > 0 || everyone
            ? new MessageMentions(Enumerable.Repeat(Guid.AllBitsSet, mentionCount).ToArray(), everyone)
            : null;
        var largest = new ChatMessageRecord(
            Guid.AllBitsSet,
            Guid.AllBitsSet,
            long.MaxValue,
            long.MaxValue,
            Guid.AllBitsSet,
            Guid.AllBitsSet,
            body,
            metadata.Length == 0 ? null : metadata,
            latest,
            DeletedAt: null,
            ParentId: reply ? Guid.AllBitsSet : null,
            EditedAt: latest,
            Mentions: mentions,
            Thread: reply ? null : new ThreadSummaryRecord(int.MaxValue, long.MaxValue, latest));
        ServerFrame frame = ChatFrames.MessageChanged(largest, DeliveryPath.Rebroadcast);
        using PooledUtf8Payload payload = FrameCodec.FormatServerFrame(frame);
        return payload.Span.Length + attachmentBytes <= maxFrameBytes;
    }

    /// <summary>UTF-8 size of the metadata text.</summary>
    public static int MetadataBytes(string metadata) => Encoding.UTF8.GetByteCount(metadata);

    /// <summary>Milliseconds for <c>Error.retryAfterMs</c>: rounded up, at least 1 so proto3 JSON never omits it.</summary>
    public static uint RetryAfterMs(TimeSpan retryAfter)
    {
        double ms = Math.Ceiling(retryAfter.TotalMilliseconds);
        return ms < 1 ? 1u : ms > uint.MaxValue ? uint.MaxValue : (uint)ms;
    }
}
