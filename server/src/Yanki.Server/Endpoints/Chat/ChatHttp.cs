using System.Globalization;
using System.Text.Json;
using Yanki.Core.Conversations;
using Yanki.Core.Data;

namespace Yanki.Server.Endpoints.Chat;

/// <summary>
/// Parsing and mapping shared by the chat handlers (docs/protocol.md "Kimlikler ve sayılar", "HTTP API
/// (M2)"). Ids are read case-insensitively in the canonical <c>8-4-4-4-12</c> form only; the zero UUID is
/// not a valid id. Counters and limits are non-negative decimal integers without sign, spaces or fraction.
/// </summary>
internal static class ChatHttp
{
    /// <summary>A request body is read up to this size; a larger one is <c>413 limit_exceeded</c>.</summary>
    internal const int MaxBodyBytes = 1024 * 1024;

    /// <summary>The outcome of reading a request body.</summary>
    /// <param name="Document">The body as a JSON object, or null when it is empty, not JSON, not an object or too large. The caller owns it.</param>
    /// <param name="TooLarge">The body was over <see cref="MaxBodyBytes"/> (then <paramref name="Document"/> is null).</param>
    internal readonly record struct RequestBody(JsonDocument? Document, bool TooLarge);

    /// <summary>A canonical, non-zero UUID.</summary>
    public static bool TryParseId(string? text, out Guid id) =>
        Guid.TryParseExact(text, "D", out id) && id != Guid.Empty;

    /// <summary>A non-negative int64 cursor (<c>beforeSeq</c>, <c>afterSeq</c>, <c>sinceRev</c>).</summary>
    public static bool TryParseCursor(string? text, out long value) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    /// <summary>A page <c>limit</c>: absent → <paramref name="defaultLimit"/>, else 1 to <paramref name="max"/>.</summary>
    public static bool TryParseLimit(string? text, int defaultLimit, int max, out int limit)
    {
        if (text is null)
        {
            limit = defaultLimit;
            return true;
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out limit) && limit >= 1 && limit <= max;
    }

    /// <summary>
    /// The query of a history or thread page: <c>beforeSeq</c> or <c>afterSeq</c> (at most one, int64 ≥ 0) and
    /// <c>limit</c> (1–100, absent → <paramref name="defaultLimit"/>). False for every <c>400</c> of the protocol.
    /// </summary>
    public static bool TryParseHistoryQuery(string? beforeSeq, string? afterSeq, string? limit, int defaultLimit, out HistoryQuery query)
    {
        query = default;
        if (beforeSeq is not null && afterSeq is not null)
        {
            return false;
        }

        HistoryDirection direction = HistoryDirection.Latest;
        long cursor = 0;
        if (beforeSeq is not null || afterSeq is not null)
        {
            direction = beforeSeq is not null ? HistoryDirection.Before : HistoryDirection.After;
            if (!TryParseCursor(beforeSeq ?? afterSeq, out cursor))
            {
                return false;
            }
        }

        if (!TryParseLimit(limit, defaultLimit, Yanki.Core.Configuration.ChatOptions.MaxPageLimit, out int pageSize))
        {
            return false;
        }

        query = new HistoryQuery(direction, cursor, pageSize);
        return true;
    }

    /// <summary>The <c>myReactions</c> envelope with no key (<c>{}</c>).</summary>
    public static IReadOnlyDictionary<Guid, IReadOnlyList<string>> NoReactions { get; } =
        System.Collections.Frozen.FrozenDictionary<Guid, IReadOnlyList<string>>.Empty;

    /// <summary>The request body as a JSON object (see <see cref="RequestBody"/>).</summary>
    public static async Task<RequestBody> ReadObjectAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength > MaxBodyBytes)
        {
            return new RequestBody(null, TooLarge: true);
        }

        using var buffer = new MemoryStream();
        byte[] chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                return new RequestBody(null, TooLarge: true);
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
        }
        catch (JsonException)
        {
            return default;
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            return default;
        }

        return new RequestBody(document, TooLarge: false);
    }

    /// <summary>A required id property of <paramref name="body"/>.</summary>
    public static bool TryGetId(JsonElement body, string name, out Guid id)
    {
        id = Guid.Empty;
        return body.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.String
            && TryParseId(value.GetString(), out id);
    }

    /// <summary>A required array of ids; every element must be a valid id.</summary>
    public static bool TryGetIdList(JsonElement body, string name, out List<Guid> ids)
    {
        ids = [];
        if (!body.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (JsonElement item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !TryParseId(item.GetString(), out Guid id))
            {
                return false;
            }

            ids.Add(id);
        }

        return true;
    }

    /// <summary>Message records as their wire objects.</summary>
    public static List<ChatMessageDto> ToDtos(IReadOnlyList<ChatMessageRecord> messages)
    {
        var result = new List<ChatMessageDto>(messages.Count);
        foreach (ChatMessageRecord message in messages)
        {
            result.Add(ToDto(message));
        }

        return result;
    }

    /// <summary>
    /// A message record as <c>yanki.v1.ChatMessage</c> JSON (deleted: no body, metadata, mentions, reactions, edit
    /// time, attachments or call card; M5: a call message carries its card as <c>call</c> and never its metadata). Every M3 field is absent at its default, so a record with M2 data maps to its M2 bytes and an M2 record
    /// allocates nothing more here.
    /// </summary>
    public static ChatMessageDto ToDto(ChatMessageRecord message) => new(
        message.Id,
        message.ConversationId,
        message.Seq,
        message.SenderId,
        message.ClientMsgId,
        Utc(message.CreatedAt),
        message.Rev,
        message.IsDeleted ? null : message.Body,
        message.IsDeleted || message.Kind == Core.Domain.MessageKind.Call ? null : message.Metadata,
        message.DeletedAt is { } deletedAt ? Utc(deletedAt) : null,
        message.ParentId,
        (ChatMessageKind)message.Kind,
        message.IsDeleted || message.EditedAt is not { } editedAt ? null : Utc(editedAt),
        message.IsDeleted || message.Mentions is not { IsEmpty: false } mentions ? null : ToDto(mentions),
        message.IsDeleted || message.Reactions is not { Count: > 0 } reactions ? null : ToDtos(reactions),
        message.Thread is { } thread ? ToDto(thread) : null,
        message.DeletedByModerator,
        message.IsDeleted || message.Attachments is not { Count: > 0 } attachments ? null : ToDtos(attachments),
        message.Call is { } card ? ToDto(card) : null);

    /// <summary>
    /// M5 (T10): a call card as its wire object (the same fields as <c>ChatFrames.CallCard</c>; kind and outcome mapped by
    /// name). A call message's stored form (its metadata column) is never written: <see cref="ToDto(ChatMessageRecord)"/>
    /// omits <c>metadata</c> for it.
    /// </summary>
    public static Calls.CallCardDto ToDto(Core.Calls.CallCardRecord card)
    {
        ArgumentNullException.ThrowIfNull(card);
        return new Calls.CallCardDto(
            card.CallId,
            card.Kind switch
            {
                Core.Domain.CallKind.Direct => Calls.CallKindDto.Direct,
                Core.Domain.CallKind.Group => Calls.CallKindDto.Group,
                Core.Domain.CallKind.Meeting => Calls.CallKindDto.Meeting,
                _ => Calls.CallKindDto.Unspecified,
            },
            card.Outcome switch
            {
                Core.Domain.CallOutcome.Completed => Calls.CallOutcomeDto.Completed,
                Core.Domain.CallOutcome.Missed => Calls.CallOutcomeDto.Missed,
                Core.Domain.CallOutcome.Declined => Calls.CallOutcomeDto.Declined,
                Core.Domain.CallOutcome.Cancelled => Calls.CallOutcomeDto.Cancelled,
                Core.Domain.CallOutcome.Failed => Calls.CallOutcomeDto.Failed,
                _ => Calls.CallOutcomeDto.None,
            },
            Utc(card.StartedAt),
            Math.Max(0, card.DurationSeconds));
    }

    /// <summary>A sync row as its wire object (M3 and M4 fields absent at their "Yoksa" value).</summary>
    public static SyncConversationDto ToDto(SyncConversationRecord conversation) => new(
        conversation.Id,
        conversation.Type,
        conversation.LastSeq,
        conversation.LastRev,
        conversation.LastReadSeq,
        conversation.VisibleFromSeq,
        conversation.MembersRev,
        conversation.Role,
        conversation.Title,
        conversation.DmPeerId,
        conversation.LastMessageAt is { } at ? Utc(at) : null,
        conversation.TeamId,
        conversation.Visibility,
        conversation.General,
        conversation.Topic,
        conversation.Archived,
        conversation.MentionCount,
        conversation.LastEveryoneSeq,
        conversation.Muted,
        conversation.NotifyLevel,
        conversation.JoinedAt is { } joined ? Utc(joined) : null);

    private static MentionsDto ToDto(MessageMentions mentions) =>
        new(mentions.UserIds.Count == 0 ? null : mentions.UserIds, mentions.Everyone);

    private static List<ReactionGroupDto> ToDtos(IReadOnlyList<ReactionGroupRecord> reactions)
    {
        var result = new List<ReactionGroupDto>(reactions.Count);
        foreach (ReactionGroupRecord group in reactions)
        {
            result.Add(new ReactionGroupDto(group.Emoji, group.Count, group.UserIds.Count == 0 ? null : group.UserIds));
        }

        return result;
    }

    /// <summary>M4 (T10): attachments as their wire objects (the same fields as <c>ChatFrames.Attachment</c>).</summary>
    private static List<Files.AttachmentDto> ToDtos(IReadOnlyList<AttachmentRecord> attachments)
    {
        var result = new List<Files.AttachmentDto>(attachments.Count);
        foreach (AttachmentRecord a in attachments)
        {
            result.Add(new Files.AttachmentDto(
                a.Id, a.Name, a.MediaType, a.Size, a.Width ?? 0, a.Height ?? 0, a.Placeholder, (Files.AttachmentState)(int)a.State, a.HasPreview));
        }

        return result;
    }

    private static ThreadSummaryDto ToDto(ThreadSummaryRecord thread) =>
        new(thread.ReplyCount, thread.LastReplySeq, thread.LastReplyAt is { } at ? Utc(at) : null);

    /// <summary>The records' times are UTC by contract; a provider that loses the kind does not shift them.</summary>
    private static DateTimeOffset Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => new DateTimeOffset(value),
        DateTimeKind.Local => new DateTimeOffset(value.ToUniversalTime()),
        _ => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)),
    };
}
