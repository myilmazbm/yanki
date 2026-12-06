using System.Text.Json.Serialization;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Search;

// The wire shapes of the M3 search endpoint (docs/protocol.md "Arama (M3, T10)"). Frozen by m3-contracts-seams with the
// OpenAPI document. Matching and ranking (the K9 box) do not change these shapes.

/// <summary>Response of <c>GET /api/v1/search</c>.</summary>
/// <param name="Results">Hits in the server's order.</param>
/// <param name="NextCursor">Unpadded base64url continuation for the same query; omitted on the last page.</param>
public sealed record SearchResponse(
    IReadOnlyList<SearchResultDto> Results,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null);

/// <summary>One hit.</summary>
/// <param name="MessageId">The message.</param>
/// <param name="ConversationId">Its conversation.</param>
/// <param name="Seq">Its seq.</param>
/// <param name="SenderId">Its author.</param>
/// <param name="CreatedAt">Its creation time.</param>
/// <param name="Snippet">A fragment of the indexed raw body (at most 200 UTF-16 units, provisional); shown as plain text.</param>
/// <param name="Highlights">[start, end) ranges in UTF-16 units of the snippet, ascending, not overlapping.</param>
/// <param name="ParentId">The thread root of a reply; omitted on a root.</param>
/// <param name="Attachments">M4: the message's files in position order, each with the ranges of its name that matched; omitted when it has none.</param>
public sealed record SearchResultDto(
    Guid MessageId,
    Guid ConversationId,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long Seq,
    Guid SenderId,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset CreatedAt,
    string Snippet,
    IReadOnlyList<HighlightDto> Highlights,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ParentId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SearchAttachmentDto>? Attachments = null)
{
    /// <summary>Never the snippet.</summary>
    public override string ToString() => $"SearchResultDto {{ MessageId = {MessageId}, Seq = {Seq} }}";
}

/// <summary>A highlight range of a snippet: [<paramref name="Start"/>, <paramref name="End"/>) in UTF-16 units.</summary>
public sealed record HighlightDto(
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int Start,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int End);

/// <summary>M4: one file of a hit. No scan state: the timeline shows it.</summary>
/// <param name="Name">The name the sender gave (1–100 UTF-16 units).</param>
/// <param name="MediaType">Its media type.</param>
/// <param name="Size">Bytes (an int64 string).</param>
/// <param name="Highlights">[start, end) ranges in UTF-16 units of the name that matched the query, ascending, not overlapping (the snippet's rule); empty when none did.</param>
public sealed record SearchAttachmentDto(
    string Name,
    string MediaType,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long Size,
    IReadOnlyList<HighlightDto> Highlights)
{
    /// <summary>Never the name.</summary>
    public override string ToString() => $"SearchAttachmentDto {{ MediaType = {MediaType}, Size = {Size} }}";
}
