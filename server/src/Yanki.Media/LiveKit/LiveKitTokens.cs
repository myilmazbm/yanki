using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yanki.Core.Media;

namespace Yanki.Media.LiveKit;

/// <summary>
/// T5: LiveKit's access tokens, signed and checked here (no SDK). A token is a compact JWT signed HS256 with a media
/// node's API secret, its issuer the node's API key (LiveKit 1.14.0, <c>livekit/protocol</c> <c>auth/accesstoken.go</c>
/// and <c>auth/verifier.go</c> at the commit 1.14.0 pins). Three kinds are made: a seat's token (one person, one room,
/// every grant written out), a room service token (the calls of <see cref="LiveKitRoomService"/>), and the doctor's
/// probe token. The same check that LiveKit applies verifies a webhook's <c>Authorization</c>.
/// </summary>
/// <remarks>
/// <para><b>Every grant written out.</b> LiveKit treats an absent <c>canPublish</c>, <c>canSubscribe</c> and
/// <c>canPublishData</c> as given (docs/spike-media.md §6 b); every field of the video grant is therefore written, the
/// booleans that only an operator's tool may hold (room create, list, admin, record, ingress, hidden, recorder, agent)
/// as <c>false</c>, and the sources a seat may publish as an explicit list. No other grant (SIP, agent, inference,
/// messaging) is written: an absent grant of those kinds is a nil pointer in LiveKit and gives nothing.</para>
/// <para><b>Nothing about another person.</b> A seat's token carries the room (the call's id) and the identity (the
/// person's own id); no display name, metadata or attributes.</para>
/// <para><b>Times.</b> <c>iat</c> and <c>nbf</c> are the issuing moment in whole seconds, <c>exp</c> the end of the
/// lifetime. LiveKit accepts a token up to sixty seconds past its <c>exp</c> (<see cref="Leeway"/>), and checks it only
/// when a connection opens. The revocation of a removal (<c>revoke_token_ts</c>) compares the token's <c>nbf</c>.</para>
/// <para>Nothing here logs; the key, the secret and the token never leave the returned string.</para>
/// </remarks>
public static class LiveKitTokens
{
    /// <summary>LiveKit's leeway for <c>exp</c> and <c>nbf</c> (<c>tokenLeeway</c> in its verifier).</summary>
    public static readonly TimeSpan Leeway = TimeSpan.FromMinutes(1);

    /// <summary>How long a room service token is valid: one call, signed for it.</summary>
    public static readonly TimeSpan ServiceLifetime = TimeSpan.FromMinutes(1);

    /// <summary>The longest token looked at by <see cref="Verify"/>; LiveKit's own are a few hundred bytes.</summary>
    public const int MaxTokenLength = 8 * 1024;

    /// <summary>The sources a publishing seat may publish (LiveKit's <c>TrackSource</c> names in lower case).</summary>
    public static IReadOnlyList<string> PublishSources { get; } = ["camera", "microphone", "screen_share", "screen_share_audio"];

    private const int SignatureLength = 32;

    /// <summary>
    /// A seat's token: <paramref name="identity"/> may join <paramref name="roomName"/> with exactly <paramref name="grants"/>.
    /// </summary>
    /// <param name="key">The node's key pair.</param>
    /// <param name="roomName">The room (the call's id, <see cref="MediaNames.RoomName"/>).</param>
    /// <param name="identity">The person's id in canonical text form.</param>
    /// <param name="grants">What the seat may do.</param>
    /// <param name="now">The issuing moment.</param>
    /// <param name="lifetime">How long the token opens a first connection (before LiveKit's leeway).</param>
    /// <returns>The token.</returns>
    public static string Seat(MediaNodeKey key, string roomName, string identity, MediaGrants grants, DateTimeOffset now, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrEmpty(roomName);
        ArgumentException.ThrowIfNullOrEmpty(identity);
        ArgumentNullException.ThrowIfNull(grants);

        var video = new VideoGrant
        {
            RoomJoin = true,
            Room = roomName,
            CanPublish = grants.CanPublish,
            CanSubscribe = grants.CanSubscribe,
            CanPublishData = grants.CanPublishData,
            PublishSources = grants.CanPublish ? PublishSources : [],
        };
        return Sign(key, identity, video, now, lifetime);
    }

    /// <summary>A room service token for one call to a node (<see cref="LiveKitRoomService"/>).</summary>
    /// <param name="key">The node's key pair.</param>
    /// <param name="grant">Which administration the call needs.</param>
    /// <param name="roomName">The room the call is about (room admin calls), or null.</param>
    /// <param name="now">The issuing moment.</param>
    /// <returns>The token.</returns>
    public static string Service(MediaNodeKey key, LiveKitServiceGrant grant, string? roomName, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(key);
        var video = new VideoGrant
        {
            RoomCreate = grant == LiveKitServiceGrant.RoomCreate,
            RoomList = grant == LiveKitServiceGrant.RoomList,
            RoomAdmin = grant == LiveKitServiceGrant.RoomAdmin,
            Room = grant == LiveKitServiceGrant.RoomAdmin ? roomName ?? string.Empty : string.Empty,
            CanPublish = false,
            CanSubscribe = false,
            CanPublishData = false,
            PublishSources = [],
        };
        return Sign(key, identity: string.Empty, video, now, ServiceLifetime);
    }

    /// <summary>
    /// The doctor's probe token: a hidden participant that may join <paramref name="roomName"/> and do nothing there
    /// (it reads the server's version from the join answer and leaves).
    /// </summary>
    internal static string Probe(MediaNodeKey key, string roomName, string identity, DateTimeOffset now)
    {
        var video = new VideoGrant
        {
            RoomJoin = true,
            Room = roomName,
            Hidden = true,
            CanPublish = false,
            CanSubscribe = false,
            CanPublishData = false,
            PublishSources = [],
        };
        return Sign(key, identity, video, now, ServiceLifetime);
    }

    /// <summary>
    /// Checks <paramref name="token"/> as LiveKit 1.14.0 does (HS256 only, the signature in constant time before any claim
    /// is read, <c>iss</c> equal to the key's name, <c>exp</c> required, <c>exp</c> and <c>nbf</c> with
    /// <see cref="Leeway"/>), and hands out its claims when it holds.
    /// </summary>
    /// <param name="token">The compact token.</param>
    /// <param name="key">The key pair it must be signed with.</param>
    /// <param name="now">The current time.</param>
    /// <param name="claims">The parsed claims when the result is <see cref="LiveKitTokenCheck.Valid"/>; the caller disposes it.</param>
    /// <returns>The outcome.</returns>
    public static LiveKitTokenCheck Verify(string? token, MediaNodeKey key, DateTimeOffset now, out JsonDocument? claims)
    {
        ArgumentNullException.ThrowIfNull(key);
        claims = null;
        if (string.IsNullOrEmpty(token) || token.Length > MaxTokenLength)
        {
            return LiveKitTokenCheck.Malformed;
        }

        int firstDot = token.IndexOf('.', StringComparison.Ordinal);
        int lastDot = token.LastIndexOf('.');
        if (firstDot <= 0 || lastDot == firstDot || lastDot == token.Length - 1 ||
            token.AsSpan(firstDot + 1, lastDot - firstDot - 1).Contains('.'))
        {
            return LiveKitTokenCheck.Malformed;
        }

        byte[] ascii = ArrayPool<byte>.Shared.Rent(token.Length);
        byte[]? secret = null;
        try
        {
            for (int i = 0; i < token.Length; i++)
            {
                char c = token[i];
                if (c is < '!' or > '~')
                {
                    return LiveKitTokenCheck.Malformed;
                }

                ascii[i] = (byte)c;
            }

            ReadOnlySpan<byte> all = ascii.AsSpan(0, token.Length);
            if (!HeaderIsHs256(all[..firstDot]))
            {
                return LiveKitTokenCheck.Invalid;
            }

            Span<byte> given = stackalloc byte[SignatureLength];
            ReadOnlySpan<byte> encodedSignature = all[(lastDot + 1)..];
            if (Base64Url.GetMaxDecodedLength(encodedSignature.Length) < SignatureLength ||
                Base64Url.DecodeFromUtf8(encodedSignature, given, out int consumed, out int written) != OperationStatus.Done ||
                consumed != encodedSignature.Length || written != SignatureLength)
            {
                return LiveKitTokenCheck.Invalid;
            }

            secret = Encoding.UTF8.GetBytes(key.ApiSecret);
            Span<byte> expected = stackalloc byte[SignatureLength];
            HMACSHA256.HashData(secret, all[..lastDot], expected);
            if (!CryptographicOperations.FixedTimeEquals(expected, given))
            {
                return LiveKitTokenCheck.Invalid;
            }

            byte[]? payload = DecodeSegment(all[(firstDot + 1)..lastDot]);
            if (payload is null)
            {
                return LiveKitTokenCheck.Invalid;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 16 });
            }
            catch (JsonException)
            {
                return LiveKitTokenCheck.Invalid;
            }

            LiveKitTokenCheck result = CheckClaims(document.RootElement, key.ApiKey, now);
            if (result != LiveKitTokenCheck.Valid)
            {
                document.Dispose();
                return result;
            }

            claims = document;
            return LiveKitTokenCheck.Valid;
        }
        finally
        {
            if (secret is not null)
            {
                CryptographicOperations.ZeroMemory(secret);
            }

            ArrayPool<byte>.Shared.Return(ascii, clearArray: true);
        }
    }

    private static string Sign(MediaNodeKey key, string identity, VideoGrant video, DateTimeOffset now, TimeSpan lifetime)
    {
        long issued = now.ToUnixTimeSeconds();
        long expires = (now + lifetime).ToUnixTimeSeconds();

        var payload = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(payload))
        {
            writer.WriteStartObject();
            writer.WriteString("iss", key.ApiKey);
            if (identity.Length > 0)
            {
                writer.WriteString("sub", identity);
            }

            writer.WriteNumber("iat", issued);
            writer.WriteNumber("nbf", issued);
            writer.WriteNumber("exp", expires);
            writer.WriteString("kind", "standard");
            writer.WritePropertyName("video");
            video.Write(writer);
            writer.WriteEndObject();
        }

        string signingInput = Header + "." + Base64Url.EncodeToString(payload.WrittenSpan);
        byte[] secret = Encoding.UTF8.GetBytes(key.ApiSecret);
        try
        {
            Span<byte> signature = stackalloc byte[SignatureLength];
            HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes(signingInput), signature);
            return signingInput + "." + Base64Url.EncodeToString(signature);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    /// <summary><c>{"alg":"HS256","typ":"JWT"}</c>, base64url.</summary>
    private static string Header { get; } = Base64Url.EncodeToString("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"u8);

    private static LiveKitTokenCheck CheckClaims(JsonElement root, string apiKey, DateTimeOffset now)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return LiveKitTokenCheck.Invalid;
        }

        if (!root.TryGetProperty("iss", out JsonElement issuer) || issuer.ValueKind != JsonValueKind.String ||
            !string.Equals(issuer.GetString(), apiKey, StringComparison.Ordinal))
        {
            return LiveKitTokenCheck.Invalid;
        }

        if (!root.TryGetProperty("exp", out JsonElement expiry) || !TryGetSeconds(expiry, out double exp))
        {
            return LiveKitTokenCheck.Invalid;
        }

        double nowSeconds = now.ToUnixTimeMilliseconds() / 1000d;
        double leeway = Leeway.TotalSeconds;
        if (nowSeconds >= exp + leeway)
        {
            return LiveKitTokenCheck.Expired;
        }

        if (root.TryGetProperty("nbf", out JsonElement notBefore))
        {
            if (!TryGetSeconds(notBefore, out double nbf))
            {
                return LiveKitTokenCheck.Invalid;
            }

            if (nowSeconds + leeway < nbf)
            {
                return LiveKitTokenCheck.Expired;
            }
        }

        return LiveKitTokenCheck.Valid;
    }

    private static bool HeaderIsHs256(ReadOnlySpan<byte> encoded)
    {
        byte[]? json = DecodeSegment(encoded);
        if (json is null)
        {
            return false;
        }

        try
        {
            using JsonDocument header = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            return header.RootElement.ValueKind == JsonValueKind.Object &&
                   header.RootElement.TryGetProperty("alg", out JsonElement alg) &&
                   alg.ValueKind == JsonValueKind.String &&
                   alg.ValueEquals("HS256"u8);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetSeconds(JsonElement element, out double seconds)
    {
        seconds = 0;
        return element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out seconds) && double.IsFinite(seconds);
    }

    private static byte[]? DecodeSegment(ReadOnlySpan<byte> encoded)
    {
        if (encoded.IsEmpty)
        {
            return null;
        }

        byte[] decoded = new byte[Base64Url.GetMaxDecodedLength(encoded.Length)];
        if (Base64Url.DecodeFromUtf8(encoded, decoded, out int consumed, out int written) != OperationStatus.Done ||
            consumed != encoded.Length)
        {
            return null;
        }

        return written == decoded.Length ? decoded : decoded.AsSpan(0, written).ToArray();
    }

    /// <summary>LiveKit's video grant, every field written (<c>auth/grants.go</c> <c>VideoGrant</c>).</summary>
    private sealed class VideoGrant
    {
        public bool RoomCreate { get; init; }

        public bool RoomList { get; init; }

        public bool RoomAdmin { get; init; }

        public bool RoomJoin { get; init; }

        public string Room { get; init; } = string.Empty;

        public bool CanPublish { get; init; }

        public bool CanSubscribe { get; init; }

        public bool CanPublishData { get; init; }

        public IReadOnlyList<string> PublishSources { get; init; } = [];

        public bool Hidden { get; init; }

        public void Write(Utf8JsonWriter writer)
        {
            writer.WriteStartObject();
            writer.WriteBoolean("roomCreate", RoomCreate);
            writer.WriteBoolean("roomList", RoomList);
            writer.WriteBoolean("roomRecord", false);
            writer.WriteBoolean("roomAdmin", RoomAdmin);
            writer.WriteBoolean("roomJoin", RoomJoin);
            writer.WriteString("room", Room);
            writer.WriteBoolean("canPublish", CanPublish);
            writer.WriteBoolean("canSubscribe", CanSubscribe);
            writer.WriteBoolean("canPublishData", CanPublishData);
            writer.WriteStartArray("canPublishSources");
            foreach (string source in PublishSources)
            {
                writer.WriteStringValue(source);
            }

            writer.WriteEndArray();
            writer.WriteBoolean("canUpdateOwnMetadata", false);
            writer.WriteBoolean("ingressAdmin", false);
            writer.WriteBoolean("hidden", Hidden);
            writer.WriteBoolean("recorder", false);
            writer.WriteBoolean("agent", false);
            writer.WriteBoolean("canSubscribeMetrics", false);
            writer.WriteBoolean("canManageAgentSession", false);
            writer.WriteStartArray("canReceiveSensitiveData");
            writer.WriteEndArray();
            writer.WriteString("destinationRoom", string.Empty);
            writer.WriteEndObject();
        }
    }
}

/// <summary>Which administration a room service token grants (one per call).</summary>
public enum LiveKitServiceGrant
{
    /// <summary><c>roomCreate</c>: create and delete rooms.</summary>
    RoomCreate,

    /// <summary><c>roomList</c>: list rooms.</summary>
    RoomList,

    /// <summary><c>roomAdmin</c> on one room: its participants (list, remove, mute, update) and its metadata.</summary>
    RoomAdmin,
}

/// <summary>What <see cref="LiveKitTokens.Verify"/> found.</summary>
public enum LiveKitTokenCheck
{
    /// <summary>Signed with the key, issued for it, inside its time.</summary>
    Valid,

    /// <summary>Not a compact JWT of printable ASCII, or longer than <see cref="LiveKitTokens.MaxTokenLength"/>.</summary>
    Malformed,

    /// <summary>Another algorithm, a signature that does not match, another issuer, or no usable <c>exp</c>.</summary>
    Invalid,

    /// <summary>Signed and issued for the key, but past <c>exp</c> or before <c>nbf</c> beyond the leeway.</summary>
    Expired,
}
