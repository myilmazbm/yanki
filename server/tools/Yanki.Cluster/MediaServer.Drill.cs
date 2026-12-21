using System.Buffers.Text;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Yanki.Cluster;

/// <summary>
/// M5 (m5-measure-drill, exit line 4 c): what the drill asks of the media server beyond a load run. A lost webhook is made
/// by LiveKit sending none (<see cref="WebhookOff"/>: the configuration has no <c>webhook</c> block, so neither a room's
/// end nor a participant's departure ever reaches the node). The load tool's calls carry no media (P57 c), so a seat
/// never has a LiveKit session of its own; <see cref="PostParticipantJoinedAsync"/> stands in for the one moment of media
/// the step needs: it posts to the node, signed as LiveKit signs (HS256 with the run's secret, issuer the key, the body's
/// SHA-256 in the <c>sha256</c> claim), the <c>participant_joined</c> a device's media session would have caused, for the
/// call's real room (its LiveKit id read from the room service). The session it names is not in LiveKit, so from that
/// moment the participant is gone and its departure is never announced: exactly a lost <c>participant_left</c>.
/// <see cref="DeleteRoomAsync"/> ends a call's room in LiveKit as a media server that lost it would (the room service's
/// <c>DeleteRoom</c>); with the webhook off its <c>room_finished</c> is lost. Tokens are made per request and never kept.
/// </summary>
internal sealed partial class MediaServer
{
    private int _webhookSequence;

    /// <summary>LiveKit sends no webhook in this run (<c>drill --media-webhook off</c>).</summary>
    public bool WebhookOff { get; set; }

    /// <summary>The LiveKit id of the room named <paramref name="roomName"/>, or null when LiveKit holds no such room.</summary>
    public async Task<string?> RoomSidAsync(string roomName, CancellationToken cancellationToken)
    {
        string body = JsonSerializer.Serialize(new { names = new[] { roomName } });
        using JsonDocument answer = await RoomServiceAsync("ListRooms", body, "{\"roomList\":true}", cancellationToken);
        if (answer.RootElement.TryGetProperty("rooms", out JsonElement rooms) && rooms.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement room in rooms.EnumerateArray())
            {
                if (room.TryGetProperty("name", out JsonElement name) && name.GetString() == roomName && room.TryGetProperty("sid", out JsonElement sid))
                {
                    return sid.GetString();
                }
            }
        }

        return null;
    }

    /// <summary>Deletes the room named <paramref name="roomName"/> in LiveKit (the room service's <c>DeleteRoom</c>).</summary>
    public async Task DeleteRoomAsync(string roomName, CancellationToken cancellationToken)
    {
        string body = JsonSerializer.Serialize(new { room = roomName });
        using JsonDocument _ = await RoomServiceAsync("DeleteRoom", body, string.Create(CultureInfo.InvariantCulture, $"{{\"roomCreate\":true,\"room\":{JsonSerializer.Serialize(roomName)}}}"), cancellationToken);
    }

    /// <summary>
    /// Posts a signed <c>participant_joined</c> for <paramref name="userId"/> in the call's room (<paramref name="roomName"/>,
    /// LiveKit id <paramref name="roomSid"/>) to <paramref name="nodeUrl"/>'s webhook route; returns the HTTP status.
    /// </summary>
    public async Task<int> PostParticipantJoinedAsync(string nodeUrl, string roomName, string roomSid, Guid userId, CancellationToken cancellationToken)
    {
        int sequence = Interlocked.Increment(ref _webhookSequence);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string body = JsonSerializer.Serialize(new
        {
            @event = "participant_joined",
            id = string.Create(CultureInfo.InvariantCulture, $"EV_drill_{now}_{sequence}"),
            createdAt = now.ToString(CultureInfo.InvariantCulture),
            room = new { name = roomName, sid = roomSid },
            participant = new { identity = userId.ToString("D"), sid = string.Create(CultureInfo.InvariantCulture, $"PA_drill_{now}_{sequence}"), state = "ACTIVE" },
        });
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        string digest = Convert.ToBase64String(SHA256.HashData(bytes));
        string token = Sign(string.Create(CultureInfo.InvariantCulture, $"{{\"iss\":\"{_apiKey}\",\"nbf\":{now - 5},\"exp\":{now + 60},\"sha256\":\"{digest}\"}}"));
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{nodeUrl.TrimEnd('/')}/internal/livekit/webhook/{NodeName}"))
        {
            Content = new ByteArrayContent(bytes),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/webhook+json");
        request.Headers.TryAddWithoutValidation("Authorization", token);
        using HttpResponseMessage answer = await http.SendAsync(request, cancellationToken);
        return (int)answer.StatusCode;
    }

    private async Task<JsonDocument> RoomServiceAsync(string method, string body, string grant, CancellationToken cancellationToken)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string token = Sign(string.Create(CultureInfo.InvariantCulture, $"{{\"iss\":\"{_apiKey}\",\"nbf\":{now - 5},\"exp\":{now + 60},\"video\":{grant}}}"));
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Url + "/twirp/livekit.RoomService/" + method))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage answer = await http.SendAsync(request, cancellationToken);
        string text = await answer.Content.ReadAsStringAsync(cancellationToken);
        return answer.IsSuccessStatusCode
            ? JsonDocument.Parse(text.Length == 0 ? "{}" : text)
            : throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"LiveKit {method} answered {(int)answer.StatusCode}"));
    }

    private string Sign(string payloadJson)
    {
        string header = Base64Url.EncodeToString("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"u8);
        string payload = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payloadJson));
        byte[] signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(_secret), Encoding.ASCII.GetBytes(header + "." + payload));
        return header + "." + payload + "." + Base64Url.EncodeToString(signature);
    }
}
