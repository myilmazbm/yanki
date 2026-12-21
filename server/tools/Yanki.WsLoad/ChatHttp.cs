using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Yanki.WsLoad;

/// <summary>One row of <c>GET /api/v1/sync</c>, as far as the generator needs it.</summary>
internal readonly record struct SyncRow(Guid Id, string Type, string? Title, long LastSeq, long LastRev, DateTimeOffset? LastMessageAt);

/// <summary>A message of a history page (<c>afterSeq</c> or <c>beforeSeq</c>).</summary>
internal readonly record struct PageMessage(Guid Id, long Seq, string? Metadata);

/// <summary>An HTTP call's outcome: status, latency to the last byte of the body, and the parsed body.</summary>
internal readonly record struct HttpOutcome<T>(HttpStatusCode Status, long ElapsedTicks, T? Body, int RetryAfterMs)
{
    public bool Ok => Status == HttpStatusCode.OK && Body is not null;

    /// <summary>No answer: the HTTP client's timeout ended the request (status 0).</summary>
    public bool TimedOut { get; init; }
}

/// <summary>A <c>/changes</c> page: how many changed messages it held and its authoritative rev range.</summary>
internal sealed record ChangesPage(int Count, long RangeFromRev, long RangeToRev, bool HasMore);

/// <summary>A history page.</summary>
internal sealed record MessagePage(IReadOnlyList<PageMessage> Messages, long RangeFrom, long RangeTo, bool HasMore);

/// <summary>
/// The chat HTTP API as a client (docs/protocol.md "HTTP API (M2)"): Bearer token, JSON bodies, int64 as strings.
/// Latency runs from the moment the caller passes (its intended time for open-loop requests) to the last byte of
/// the body; parsing happens after the clock stops.
/// </summary>
internal sealed class ChatHttp(HttpClient client, Uri baseAddress)
{
    /// <summary>The HTTP client (the upload traffic of M4 sends its own requests through it; <see cref="FileTraffic"/>).</summary>
    public HttpClient Client => client;

    /// <summary>The origin the requests go to.</summary>
    public Uri BaseAddress => baseAddress;

    public async Task<HttpOutcome<List<SyncRow>>> SyncAsync(string token, long startTicks, CancellationToken cancellationToken)
    {
        (HttpStatusCode status, long elapsed, byte[]? body, int retry) = await GetAsync("api/v1/sync", token, startTicks, cancellationToken);
        return new(status, elapsed, status == HttpStatusCode.OK && body is not null ? ParseSync(body) : null, retry);
    }

    public async Task<HttpOutcome<MessagePage>> MessagesAsync(
        string token,
        Guid conversation,
        long? afterSeq,
        long? beforeSeq,
        int limit,
        long startTicks,
        CancellationToken cancellationToken)
    {
        string query = afterSeq is { } after
            ? $"?afterSeq={after.ToString(CultureInfo.InvariantCulture)}&limit={limit.ToString(CultureInfo.InvariantCulture)}"
            : beforeSeq is { } before
                ? $"?beforeSeq={before.ToString(CultureInfo.InvariantCulture)}&limit={limit.ToString(CultureInfo.InvariantCulture)}"
                : $"?limit={limit.ToString(CultureInfo.InvariantCulture)}";
        (HttpStatusCode status, long elapsed, byte[]? body, int retry) =
            await GetAsync($"api/v1/conversations/{conversation:D}/messages{query}", token, startTicks, cancellationToken);
        return new(status, elapsed, status == HttpStatusCode.OK && body is not null ? ParsePage(body) : null, retry);
    }

    /// <summary>M5: <c>GET /api/v1/calls</c> (docs/protocol.md "Arama uçları"); the body is the number of calls listed.</summary>
    public async Task<HttpOutcome<int>> CallsAsync(string token, long startTicks, CancellationToken cancellationToken)
    {
        (HttpStatusCode status, long elapsed, byte[]? body, int retry) = await GetAsync("api/v1/calls", token, startTicks, cancellationToken);
        return new(status, elapsed, status == HttpStatusCode.OK && body is not null ? CountCalls(body) : 0, retry);
    }

    /// <summary>The length of the top-level <c>calls</c> array.</summary>
    internal static int CountCalls(byte[] body)
    {
        using JsonDocument document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty("calls", out JsonElement calls) && calls.ValueKind == JsonValueKind.Array ? calls.GetArrayLength() : 0;
    }

    /// <summary><c>GET /api/v1/conversations/{id}/changes?sinceRev=…&amp;limit=…</c> (M2, docs/protocol.md).</summary>
    public async Task<HttpOutcome<ChangesPage>> ChangesAsync(string token, Guid conversation, long sinceRev, int limit, long startTicks, CancellationToken cancellationToken)
    {
        string query = $"?sinceRev={sinceRev.ToString(CultureInfo.InvariantCulture)}&limit={limit.ToString(CultureInfo.InvariantCulture)}";
        (HttpStatusCode status, long elapsed, byte[]? body, int retry) =
            await GetAsync($"api/v1/conversations/{conversation:D}/changes{query}", token, startTicks, cancellationToken);
        return new(status, elapsed, status == HttpStatusCode.OK && body is not null ? ParseChanges(body) : null, retry);
    }

    internal static ChangesPage ParseChanges(byte[] body)
    {
        int count = 0;
        long from = 0;
        long to = 0;
        bool hasMore = false;
        var reader = new Utf8JsonReader(body);
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("changes"))
            {
                reader.Read();
                while (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                {
                    count++;
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("rangeFromRev"))
            {
                reader.Read();
                from = FrameCodec.ReadInt64(ref reader);
            }
            else if (reader.ValueTextEquals("rangeToRev"))
            {
                reader.Read();
                to = FrameCodec.ReadInt64(ref reader);
            }
            else if (reader.ValueTextEquals("hasMore"))
            {
                reader.Read();
                hasMore = reader.GetBoolean();
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        return new ChangesPage(count, from, to, hasMore);
    }

    /// <summary>
    /// M5: a call write (<c>POST</c>, docs/protocol.md "Arama uçları") with a small JSON body (or none); latency from
    /// <paramref name="startTicks"/> to the last byte. The outcome's body is the call's id from <c>{"call":{"id"}}</c>
    /// (empty when the answer has none). The answer's media pair (url, token) is never read or kept.
    /// </summary>
    public async Task<HttpOutcome<Guid>> CallWriteAsync(string path, string token, string? json, long startTicks, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseAddress, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = new StringContent(json ?? "{}", System.Text.Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        long elapsed = Stopwatch.GetTimestamp() - startTicks;
        int retry = response.Headers.RetryAfter?.Delta is { } delta ? (int)delta.TotalMilliseconds : 0;
        Guid id = response.IsSuccessStatusCode ? CallIdOf(body) : Guid.Empty;
        return new(response.StatusCode, elapsed, id, retry);
    }

    /// <summary>The <c>call.id</c> of a call answer; empty when absent.</summary>
    internal static Guid CallIdOf(byte[] body)
    {
        if (body.Length == 0)
        {
            return Guid.Empty;
        }

        using JsonDocument document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty("call", out JsonElement call)
            && call.TryGetProperty("id", out JsonElement id)
            && id.GetString() is { } text
            && Guid.TryParse(text, CultureInfo.InvariantCulture, out Guid parsed)
                ? parsed
                : Guid.Empty;
    }

    private async Task<(HttpStatusCode, long, byte[]?, int)> GetAsync(string path, string token, long startTicks, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseAddress, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        long elapsed = Stopwatch.GetTimestamp() - startTicks;
        int retry = response.Headers.RetryAfter?.Delta is { } delta ? (int)delta.TotalMilliseconds : 0;
        return (response.StatusCode, elapsed, response.IsSuccessStatusCode ? body : null, retry);
    }

    internal static List<SyncRow> ParseSync(byte[] body)
    {
        var rows = new List<SyncRow>();
        var reader = new Utf8JsonReader(body);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("conversations") && reader.CurrentDepth == 1)
            {
                reader.Read();
                while (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                {
                    Guid id = Guid.Empty;
                    string type = string.Empty;
                    string? title = null;
                    long lastSeq = 0;
                    long lastRev = 0;
                    DateTimeOffset? lastMessageAt = null;
                    while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                    {
                        if (reader.ValueTextEquals("id"))
                        {
                            reader.Read();
                            id = Guid.Parse(reader.GetString()!, CultureInfo.InvariantCulture);
                        }
                        else if (reader.ValueTextEquals("type"))
                        {
                            reader.Read();
                            type = reader.GetString() ?? string.Empty;
                        }
                        else if (reader.ValueTextEquals("title"))
                        {
                            reader.Read();
                            title = reader.GetString();
                        }
                        else if (reader.ValueTextEquals("lastSeq"))
                        {
                            reader.Read();
                            lastSeq = FrameCodec.ReadInt64(ref reader);
                        }
                        else if (reader.ValueTextEquals("lastRev"))
                        {
                            reader.Read();
                            lastRev = FrameCodec.ReadInt64(ref reader);
                        }
                        else if (reader.ValueTextEquals("lastMessageAt"))
                        {
                            reader.Read();
                            lastMessageAt = DateTimeOffset.Parse(reader.GetString()!, CultureInfo.InvariantCulture);
                        }
                        else
                        {
                            reader.Read();
                            reader.Skip();
                        }
                    }

                    rows.Add(new SyncRow(id, type, title, lastSeq, lastRev, lastMessageAt));
                }
            }
        }

        return rows;
    }

    internal static MessagePage ParsePage(byte[] body)
    {
        var messages = new List<PageMessage>();
        long rangeFrom = 0;
        long rangeTo = 0;
        bool hasMore = false;
        var reader = new Utf8JsonReader(body);
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("messages"))
            {
                reader.Read();
                while (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                {
                    Guid id = Guid.Empty;
                    long seq = 0;
                    string? metadata = null;
                    while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                    {
                        if (reader.ValueTextEquals("id"))
                        {
                            reader.Read();
                            id = Guid.Parse(reader.GetString()!, CultureInfo.InvariantCulture);
                        }
                        else if (reader.ValueTextEquals("seq"))
                        {
                            reader.Read();
                            seq = FrameCodec.ReadInt64(ref reader);
                        }
                        else if (reader.ValueTextEquals("metadata"))
                        {
                            reader.Read();
                            metadata = reader.GetString();
                        }
                        else
                        {
                            reader.Read();
                            reader.Skip();
                        }
                    }

                    messages.Add(new PageMessage(id, seq, metadata));
                }
            }
            else if (reader.ValueTextEquals("rangeFrom"))
            {
                reader.Read();
                rangeFrom = FrameCodec.ReadInt64(ref reader);
            }
            else if (reader.ValueTextEquals("rangeTo"))
            {
                reader.Read();
                rangeTo = FrameCodec.ReadInt64(ref reader);
            }
            else if (reader.ValueTextEquals("hasMore"))
            {
                reader.Read();
                hasMore = reader.GetBoolean();
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        return new MessagePage(messages, rangeFrom, rangeTo, hasMore);
    }
}
