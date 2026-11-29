using System.Text;
using System.Text.Json;
using Yanki.Core.Conversations;
using Yanki.Protocol.V1;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Protocol;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// The frame and size checks of the requests (docs/protocol.md "Gönderim" steps 1 and 2, "Kimlikler ve
/// sayılar"). Pure functions; no I/O.
/// </summary>
internal static class RequestRules
{
    /// <summary>Upper bound of everything in an encoded <c>MessageAppended</c> except body and metadata (ids, numbers, times, names).</summary>
    private const int EventOverheadBytes = 1_024;

    /// <summary>Most UTF-8 bytes one UTF-16 unit can take inside a JSON string (<c>\uXXXX</c>).</summary>
    private const int MaxEscapedBytesPerChar = 6;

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
    /// Whether the message, as any recipient will receive it (<c>MessageAppended</c> or a later
    /// <c>MessageChanged</c>, with the largest ids, numbers and times), fits in <paramref name="maxFrameBytes"/>
    /// (docs/protocol.md "Gönderim" step 2: the server accepts no message it cannot deliver in one
    /// frame). A cheap upper bound decides almost always; only a body and metadata close to the limit are
    /// encoded once to measure them exactly.
    /// </summary>
    public static bool FitsInOneFrame(string body, string metadata, int maxFrameBytes)
    {
        long upperBound = EventOverheadBytes + ((long)MaxEscapedBytesPerChar * (body.Length + metadata.Length));
        if (upperBound <= maxFrameBytes)
        {
            return true;
        }

        var largest = new ChatMessageRecord(
            Guid.AllBitsSet,
            Guid.AllBitsSet,
            long.MaxValue,
            long.MaxValue,
            Guid.AllBitsSet,
            Guid.AllBitsSet,
            body,
            metadata.Length == 0 ? null : metadata,
            new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc).AddTicks(9_999_999),
            DeletedAt: null);
        ServerFrame frame = ChatFrames.MessageChanged(largest, DeliveryPath.Rebroadcast);
        using PooledUtf8Payload payload = FrameCodec.FormatServerFrame(frame);
        return payload.Span.Length <= maxFrameBytes;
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
