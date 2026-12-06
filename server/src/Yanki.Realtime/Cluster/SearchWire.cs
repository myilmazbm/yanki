using Google.Protobuf;
using Yanki.Cluster.V1;
using Yanki.Core.Configuration;
using Yanki.Core.Search;
using CoreSearchScope = Yanki.Core.Search.SearchScope;
using WireSearchScope = Yanki.Cluster.V1.SearchScope;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// The one translation between the search seam's records (<c>Yanki.Core.Search</c>) and the mesh <c>SearchService</c>
/// messages (<c>mesh.proto</c>), used by both sides: the api node builds the request with <see cref="ToRequest"/>, the
/// search node (over the mesh, or in process on a node with both roles) reads it back with <see cref="TryReadRequest"/>.
/// The search node treats every field as untrusted and checks the bounds mesh.proto gives.
/// </summary>
internal static class SearchWire
{
    /// <summary>
    /// Largest <c>SearchService</c> message, both directions and both sides, set explicitly on the service and the client
    /// (mesh.proto). A request at the 20,000-scope limit (P20 (ec)) encodes to at most about 1.2 MB (a scope is at most
    /// 60 bytes: the 36-character id and two 64-bit varints with their tags; the text, 20 senders and the cursor add a few
    /// kB), a response to at most 50 hits of a few hundred bytes: 4 MiB leaves more than three times room.
    /// </summary>
    public const int MaxMessageBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Longest cursor in bytes a search node reads: the HTTP cursor is at most 1,024 base64url characters (768 bytes).
    /// </summary>
    public const int MaxCursorBytes = SearchOptions.MaxCursorLength / 4 * 3;

    /// <summary>The mesh request of <paramref name="query"/>.</summary>
    public static SearchRequest ToRequest(SearchIndexQuery query, Guid requestId)
    {
        ArgumentNullException.ThrowIfNull(query);

        var request = new SearchRequest
        {
            RequestId = requestId.ToString("D"),
            Query = query.Text,
            AfterUnixMs = query.After is { } after ? CeilingUnixMs(after) : 0,
            BeforeUnixMs = query.Before is { } before ? CeilingUnixMs(before) : 0,
            Limit = (uint)Math.Clamp(query.Limit, 0, int.MaxValue),
            Cursor = query.Cursor.IsEmpty ? ByteString.Empty : ByteString.CopyFrom(query.Cursor.Span),
            HasFile = query.HasFile,
        };

        foreach (CoreSearchScope scope in query.Scopes)
        {
            request.Scopes.Add(new WireSearchScope
            {
                ConversationId = scope.ConversationId.ToString("D"),
                VisibleFromSeq = scope.VisibleFromSeq,
                LastSeq = scope.LastSeq,
            });
        }

        foreach (Guid sender in query.SenderIds)
        {
            request.SenderIds.Add(sender.ToString("D"));
        }

        return request;
    }

    /// <summary>
    /// Reads a mesh request into the seam's query. False with a short reason from a closed set (logged) when a field is
    /// outside mesh.proto's bounds; the node then answers <c>INVALID_ARGUMENT</c>.
    /// </summary>
    public static bool TryReadRequest(SearchRequest request, out SearchIndexQuery? query, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(request);
        query = null;

        if (request.Scopes.Count is 0 or > SearchOptions.MaxScopes)
        {
            reason = "scopes";
            return false;
        }

        if (request.Limit is < 1 or > SearchOptions.MaxLimit)
        {
            reason = "limit";
            return false;
        }

        if (request.SenderIds.Count > SearchOptions.MaxSenders)
        {
            reason = "senders";
            return false;
        }

        if (request.Cursor.Length > MaxCursorBytes)
        {
            reason = "cursor";
            return false;
        }

        if (request.AfterUnixMs < 0 || request.BeforeUnixMs < 0)
        {
            reason = "time";
            return false;
        }

        if (SearchQueryText.TryParse(request.Query, out _) is not (SearchQueryTextStatus.Ok or SearchQueryTextStatus.Empty))
        {
            reason = "query";
            return false;
        }

        var scopes = new CoreSearchScope[request.Scopes.Count];
        for (int i = 0; i < scopes.Length; i++)
        {
            WireSearchScope scope = request.Scopes[i];
            if (!TryParseId(scope.ConversationId, out Guid conversationId) || scope.VisibleFromSeq < 1 || scope.LastSeq < 0)
            {
                reason = "scope";
                return false;
            }

            scopes[i] = new CoreSearchScope(conversationId, scope.VisibleFromSeq, scope.LastSeq);
        }

        var senders = new Guid[request.SenderIds.Count];
        for (int i = 0; i < senders.Length; i++)
        {
            if (!TryParseId(request.SenderIds[i], out senders[i]))
            {
                reason = "senders";
                return false;
            }
        }

        query = new SearchIndexQuery(
            request.Query,
            scopes,
            senders,
            request.AfterUnixMs == 0 ? null : DateTime.UnixEpoch.AddMilliseconds(request.AfterUnixMs),
            request.BeforeUnixMs == 0 ? null : DateTime.UnixEpoch.AddMilliseconds(request.BeforeUnixMs),
            (int)request.Limit,
            request.Cursor.Memory,
            request.HasFile);
        reason = null;
        return true;
    }

    /// <summary>The mesh response of an index page.</summary>
    public static SearchResponse ToResponse(SearchIndexPage page)
    {
        ArgumentNullException.ThrowIfNull(page);

        var response = new SearchResponse
        {
            NextCursor = page.NextCursor.IsEmpty ? ByteString.Empty : ByteString.CopyFrom(page.NextCursor.Span),
        };
        foreach (SearchHitRecord hit in page.Hits)
        {
            var wire = new SearchHit
            {
                MessageId = hit.MessageId.ToString("D"),
                ConversationId = hit.ConversationId.ToString("D"),
                Seq = hit.Seq,
                SenderId = hit.SenderId.ToString("D"),
                CreatedAtUnixMs = new DateTimeOffset(DateTime.SpecifyKind(hit.CreatedAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
                ParentId = hit.ParentId is { } parent ? parent.ToString("D") : string.Empty,
                Snippet = hit.Snippet,
            };
            foreach (SearchHighlight highlight in hit.Highlights)
            {
                wire.Highlights.Add(Range(highlight));
            }

            foreach (SearchAttachment attachment in hit.Attachments ?? [])
            {
                var file = new SearchHitAttachment { Name = attachment.Name, MediaType = attachment.MediaType, Size = attachment.Size };
                foreach (SearchHighlight highlight in attachment.Highlights ?? [])
                {
                    file.Highlights.Add(Range(highlight));
                }

                wire.Attachments.Add(file);
            }

            response.Hits.Add(wire);
        }

        return response;
    }

    /// <summary>
    /// Reads a search node's response back. False when a hit does not parse (a defect or a version skew of that node;
    /// the caller then tries another node).
    /// </summary>
    public static bool TryReadResponse(SearchResponse response, out IReadOnlyList<SearchHitRecord> hits)
    {
        ArgumentNullException.ThrowIfNull(response);

        var list = new List<SearchHitRecord>(response.Hits.Count);
        hits = list;
        foreach (SearchHit hit in response.Hits)
        {
            if (!TryParseId(hit.MessageId, out Guid messageId) ||
                !TryParseId(hit.ConversationId, out Guid conversationId) ||
                !TryParseId(hit.SenderId, out Guid senderId))
            {
                return false;
            }

            Guid? parentId = null;
            if (hit.ParentId.Length > 0)
            {
                if (!TryParseId(hit.ParentId, out Guid parent))
                {
                    return false;
                }

                parentId = parent;
            }

            SearchHighlight[] highlights = Highlights(hit.Highlights);
            SearchAttachment[]? attachments = null;
            if (hit.Attachments.Count > 0)
            {
                attachments = new SearchAttachment[hit.Attachments.Count];
                for (int i = 0; i < attachments.Length; i++)
                {
                    SearchHitAttachment file = hit.Attachments[i];
                    attachments[i] = new SearchAttachment(file.Name, file.MediaType, file.Size, Highlights(file.Highlights));
                }
            }

            list.Add(new SearchHitRecord(
                messageId,
                conversationId,
                hit.Seq,
                senderId,
                DateTimeOffset.FromUnixTimeMilliseconds(hit.CreatedAtUnixMs).UtcDateTime,
                parentId,
                hit.Snippet,
                highlights,
                attachments));
        }

        return true;
    }

    private static HighlightRange Range(SearchHighlight highlight) =>
        new() { Start = (uint)Math.Max(0, highlight.Start), End = (uint)Math.Max(0, highlight.End) };

    private static SearchHighlight[] Highlights(Google.Protobuf.Collections.RepeatedField<HighlightRange> ranges)
    {
        var highlights = new SearchHighlight[ranges.Count];
        for (int i = 0; i < highlights.Length; i++)
        {
            HighlightRange range = ranges[i];
            highlights[i] = new SearchHighlight((int)Math.Min(range.Start, int.MaxValue), (int)Math.Min(range.End, int.MaxValue));
        }

        return highlights;
    }

    /// <summary>
    /// Unix milliseconds of <paramref name="time"/>, rounded up: with creation times kept to the millisecond,
    /// <c>t ≥ x ⇔ t ≥ ceil(x)</c> and <c>t &lt; x ⇔ t &lt; ceil(x)</c>, so both bounds keep their meaning.
    /// </summary>
    public static long CeilingUnixMs(DateTime time)
    {
        long ticks = DateTime.SpecifyKind(time, DateTimeKind.Utc).Ticks - DateTime.UnixEpoch.Ticks;
        long ms = ticks / TimeSpan.TicksPerMillisecond;
        return ticks % TimeSpan.TicksPerMillisecond > 0 ? ms + 1 : ms;
    }

    private static bool TryParseId(string text, out Guid id) => Guid.TryParseExact(text, "D", out id) && id != Guid.Empty;
}
