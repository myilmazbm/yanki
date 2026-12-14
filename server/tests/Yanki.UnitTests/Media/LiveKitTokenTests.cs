using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yanki.Core.Domain;
using Yanki.Core.Media;
using Yanki.Media.LiveKit;

namespace Yanki.UnitTests.Media;

/// <summary>
/// T5: the seat's token writes every grant out (LiveKit gives an unwritten <c>canPublish</c>, <c>canSubscribe</c> and
/// <c>canPublishData</c>), its rights follow the role (a webinar's viewer cannot publish), and it says nothing about
/// anyone but its holder; the check refuses what LiveKit refuses.
/// </summary>
public sealed class LiveKitTokenTests
{
    private static readonly MediaNodeKey Key = new("APIunit", "unit-secret-0123456789abcdef0123456789abcdef");
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private const string Room = "0190f0a1-0000-7000-8000-000000000001";
    private const string Identity = "0190f0a1-0000-7000-8000-0000000000aa";

    /// <summary>Every field of LiveKit 1.14.0's video grant (<c>auth/grants.go</c>): a grant added later fails this list.</summary>
    private static readonly string[] VideoFields =
    [
        "roomCreate", "roomList", "roomRecord", "roomAdmin", "roomJoin", "room", "canPublish", "canSubscribe", "canPublishData",
        "canPublishSources", "canUpdateOwnMetadata", "ingressAdmin", "hidden", "recorder", "agent", "canSubscribeMetrics",
        "canManageAgentSession", "canReceiveSensitiveData", "destinationRoom",
    ];

    [Theory]
    [InlineData(CallParticipantRole.Participant, true)]
    [InlineData(CallParticipantRole.Host, true)]
    [InlineData(CallParticipantRole.Cohost, true)]
    [InlineData(CallParticipantRole.Viewer, false)]
    public void A_seats_token_writes_every_grant_and_its_rights_follow_the_role(CallParticipantRole role, bool publishes)
    {
        string token = LiveKitTokens.Seat(Key, Room, Identity, MediaGrants.For(role), Now, TimeSpan.FromSeconds(120));
        using JsonDocument claims = Payload(token);
        JsonElement root = claims.RootElement;

        // The claims are exactly these: no name, metadata, attributes, room configuration or another grant kind.
        Assert.Equal(["exp", "iat", "iss", "kind", "nbf", "sub", "video"], root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(Key.ApiKey, root.GetProperty("iss").GetString());
        Assert.Equal(Identity, root.GetProperty("sub").GetString());
        Assert.Equal(Now.ToUnixTimeSeconds(), root.GetProperty("nbf").GetInt64());
        Assert.Equal(Now.ToUnixTimeSeconds() + 120, root.GetProperty("exp").GetInt64());

        JsonElement video = root.GetProperty("video");
        Assert.Equal(VideoFields.Order(StringComparer.Ordinal), video.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.True(video.GetProperty("roomJoin").GetBoolean());
        Assert.Equal(Room, video.GetProperty("room").GetString());
        Assert.Equal(publishes, video.GetProperty("canPublish").GetBoolean());
        Assert.Equal(publishes, video.GetProperty("canPublishData").GetBoolean());
        Assert.True(video.GetProperty("canSubscribe").GetBoolean());
        Assert.Equal(
            publishes ? ["camera", "microphone", "screen_share", "screen_share_audio"] : [],
            video.GetProperty("canPublishSources").EnumerateArray().Select(s => s.GetString()));
        foreach (string never in (string[])["roomCreate", "roomList", "roomRecord", "roomAdmin", "canUpdateOwnMetadata", "ingressAdmin",
                                            "hidden", "recorder", "agent", "canSubscribeMetrics", "canManageAgentSession"])
        {
            Assert.False(video.GetProperty(never).GetBoolean(), never);
        }

        Assert.Equal(0, video.GetProperty("canReceiveSensitiveData").GetArrayLength());
        Assert.Equal(string.Empty, video.GetProperty("destinationRoom").GetString());
    }

    [Fact]
    public void The_check_refuses_what_LiveKit_refuses_and_keeps_its_minute_of_leeway()
    {
        string token = LiveKitTokens.Seat(Key, Room, Identity, MediaGrants.For(CallParticipantRole.Participant), Now, TimeSpan.FromSeconds(120));

        Assert.Equal(LiveKitTokenCheck.Valid, Check(token, Key, Now));
        Assert.Equal(LiveKitTokenCheck.Valid, Check(token, Key, Now.AddSeconds(179)));
        Assert.Equal(LiveKitTokenCheck.Expired, Check(token, Key, Now.AddSeconds(180)));
        Assert.Equal(LiveKitTokenCheck.Invalid, Check(token, Key with { ApiSecret = "another-secret-0123456789abcdef0123456789" }, Now));
        Assert.Equal(LiveKitTokenCheck.Invalid, Check(token, Key with { ApiKey = "APIother" }, Now));

        // A payload changed after signing, an unsigned token, no exp, garbage.
        string[] parts = token.Split('.');
        string grown = parts[0] + "." + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(Base64Url.DecodeFromChars(parts[1])).Replace("\"canPublish\":true", "\"canPublish\":true,\"roomAdmin\":true", StringComparison.Ordinal))) + "." + parts[2];
        Assert.Equal(LiveKitTokenCheck.Invalid, Check(grown, Key, Now));
        Assert.Equal(LiveKitTokenCheck.Invalid, Check(Header("none") + "." + parts[1] + "." + parts[2], Key, Now));
        Assert.Equal(LiveKitTokenCheck.Malformed, Check(Header("none") + "." + parts[1] + ".", Key, Now));
        Assert.Equal(LiveKitTokenCheck.Invalid, Check(Signed($"{{\"iss\":\"{Key.ApiKey}\"}}"), Key, Now));
        Assert.Equal(LiveKitTokenCheck.Malformed, Check("not a token", Key, Now));
    }

    [Fact]
    public void The_version_is_read_from_a_join_answer()
    {
        // SignalResponse { join (1) { server_version (4) = "1.13.0", server_info (12) { version (2) = "1.14.0" } } }
        byte[] info = [0x12, 6, .. "1.14.0"u8];
        byte[] join = [0x22, 6, .. "1.13.0"u8, 0x62, (byte)info.Length, .. info];
        byte[] response = [0x0A, (byte)join.Length, .. join];
        Assert.Equal("1.14.0", LiveKitVersionProbe.VersionOf(response));
        Assert.Null(LiveKitVersionProbe.VersionOf([0x12, 0]));
    }

    private static LiveKitTokenCheck Check(string token, MediaNodeKey key, DateTimeOffset now)
    {
        LiveKitTokenCheck check = LiveKitTokens.Verify(token, key, now, out JsonDocument? claims);
        claims?.Dispose();
        return check;
    }

    private static JsonDocument Payload(string token) => JsonDocument.Parse(Base64Url.DecodeFromChars(token.Split('.')[1]));

    private static string Header(string alg) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"{{\"alg\":\"{alg}\",\"typ\":\"JWT\"}}"));

    private static string Signed(string payload)
    {
        string input = Header("HS256") + "." + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payload));
        return input + "." + Base64Url.EncodeToString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Key.ApiSecret), Encoding.ASCII.GetBytes(input)));
    }
}
