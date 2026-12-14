using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Yanki.Cluster.V1;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Push;
using Yanki.Core.Text;
using Yanki.Protocol.V1;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Protocol;
using Yanki.Server.Endpoints.Calls;

namespace Yanki.UnitTests.Contracts;

/// <summary>
/// M5 (m5-contracts): the call card keeps the largest call message inside one frame through the one formula
/// (<see cref="MessageStateSize.CallCardBytes"/>); the HTTP shapes hold the proto's field and enum names (one spelling for
/// the hint, the card and the reads); the relay's request carries nothing but its four fields and closed header set; and the
/// pure checks a regression would hide behind (the allow-list's whole labels, the endpoint's https and 443, the link
/// secret's exact form).
/// </summary>
public sealed class CallContractTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly DateTime Latest = new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc).AddTicks(9_999_999);

    [Fact]
    public void The_worst_call_card_stays_inside_its_term()
    {
        int card = Length(Message(WorstCard())) - Length(Message(null));

        Assert.True(card <= MessageStateSize.CallCardBytes, $"the card took {card} bytes, the term is {MessageStateSize.CallCardBytes}");
        Assert.Equal(43, MessageStateSize.CallCardUnits(hasCard: true));
        Assert.Equal(0, MessageStateSize.CallCardUnits(hasCard: false));
        output.WriteLine($"worst call card {card} B of {MessageStateSize.CallCardBytes}");
    }

    [Theory]
    [InlineData(65_536, 20, 20)]
    [InlineData(32_768, 50, 30)]
    public void The_worst_call_message_fits_the_frame_through_the_one_formula(int maxFrameBytes, int maxMentions, int maxReactions)
    {
        // The M3 worst state of a reacted message, the card, and body plus metadata at what the bound still allows: a call
        // message carries no body, so this is more than the contract can produce.
        int units = MessageStateSize.MaxTextUnits(maxFrameBytes, maxMentions, maxReactions) - MessageStateSize.CallCardUnits(hasCard: true);
        Assert.True(units > 0);
        ChatMessage message = ChatFrames.Message(WorstRecord(new string('\u0001', units), maxMentions, maxReactions));
        message.Kind = MessageKind.Call;
        message.Call = WorstCard();

        using PooledUtf8Payload payload = FrameCodec.FormatServerFrame(new ServerFrame
        {
            Id = Guid.AllBitsSet.ToString("D"),
            MessageChanged = new MessageChanged { Message = message, Path = DeliveryPath.Rebroadcast },
        });
        Assert.True(payload.Span.Length <= maxFrameBytes, $"{payload.Span.Length} > {maxFrameBytes}");
    }

    [Fact]
    public void The_card_dto_has_exactly_the_proto_fields_and_the_sets_their_proto_names()
    {
        AssertSameFields(CallCard.Descriptor, typeof(CallCardDto));
        AssertNames<CallKindDto>("CallKind", new CallKindConverter());
        AssertNames<CallStateDto>("CallState", new CallStateConverter());
        AssertNames<CallOutcomeDto>("CallOutcome", new CallOutcomeConverter());
        AssertNames<CallParticipantStateDto>("CallParticipantState", new CallParticipantStateConverter());

        // The participant states share their numbers with the stored ones (the stored "invited" is the wire's absent value).
        Assert.Equal(
            Enum.GetValues<Yanki.Core.Domain.CallParticipantState>().Select(static s => (int)s),
            Enum.GetValues<CallParticipantStateDto>().Take(Enum.GetValues<Yanki.Core.Domain.CallParticipantState>().Length).Select(static s => (int)s));
    }

    [Fact]
    public void The_relay_request_carries_only_the_target_the_closed_headers_the_body_and_a_deadline()
    {
        // T15 c: no user, conversation, device or key field can be expressed; a new field or header name is a visible
        // contract change (M6 adds header names, nothing else).
        Assert.Equal(["target_url", "headers", "body", "deadline_ms"], PushSendRequest.Descriptor.Fields.InFieldNumberOrder().Select(static f => f.Name));
        Assert.Equal(["name", "value"], RelayHeader.Descriptor.Fields.InFieldNumberOrder().Select(static f => f.Name));
        Assert.Equal(
            ["RELAY_HEADER_NAME_UNSPECIFIED", "RELAY_HEADER_NAME_TTL", "RELAY_HEADER_NAME_URGENCY", "RELAY_HEADER_NAME_TOPIC",
             "RELAY_HEADER_NAME_CONTENT_ENCODING", "RELAY_HEADER_NAME_CONTENT_TYPE", "RELAY_HEADER_NAME_AUTHORIZATION"],
            RelayReflection.Descriptor.EnumTypes.Single(static e => e.Name == "RelayHeaderName").Values.Select(static v => v.Name));
    }

    [Theory]
    [InlineData("notify.windows.com", "notify.windows.com", true)]
    [InlineData("db5.notify.windows.com", "notify.windows.com", true)]
    [InlineData("DB5.Notify.Windows.com", "notify.windows.com", true)]
    [InlineData("evilnotify.windows.com", "notify.windows.com", false)]
    [InlineData("notify.windows.com.corp.example", "notify.windows.com", false)]
    [InlineData("windows.com", "notify.windows.com", false)]
    public void The_allow_list_matches_on_whole_labels(string host, string suffix, bool matches) =>
        Assert.Equal(matches, PushContract.HostMatches(host, suffix));

    [Theory]
    [InlineData("https://fcm.googleapis.com/fcm/send/abc", true)]
    [InlineData("https://db5.notify.windows.com:443/w/?token=abc", true)]
    [InlineData("http://fcm.googleapis.com/fcm/send/abc", false)]
    [InlineData("https://fcm.googleapis.com:8443/fcm/send/abc", false)]
    [InlineData("https://user@fcm.googleapis.com/fcm/send/abc", false)]
    [InlineData("https://192.0.2.1/push", false)]
    [InlineData("https://fcm.googleapis.com/fcm/send/abc#x", false)]
    [InlineData("https://fcm.googleapis.com/fcm/send/ab c", false)]
    public void A_subscription_address_is_https_on_443_with_a_host_name(string endpoint, bool valid) =>
        Assert.Equal(valid, PushContract.IsEndpoint(endpoint));

    [Fact]
    public void The_subscription_keys_and_the_link_secret_have_exactly_their_form()
    {
        byte[] point = [4, .. Enumerable.Repeat((byte)7, PushContract.P256dhBytes - 1)];
        Assert.True(PushContract.TryDecodeP256dh(Convert.ToBase64String(point).TrimEnd('=').Replace('+', '-').Replace('/', '_'), out byte[] key));
        Assert.Equal(point, key);
        point[0] = 3;
        Assert.False(PushContract.TryDecodeP256dh(Convert.ToBase64String(point).TrimEnd('=').Replace('+', '-').Replace('/', '_'), out _));
        Assert.True(PushContract.TryDecodeAuthSecret("AAAAAAAAAAAAAAAAAAAAAA", out byte[] auth));
        Assert.Equal(PushContract.AuthSecretBytes, auth.Length);
        Assert.False(PushContract.TryDecodeAuthSecret("AAAAAAAAAAAAAAAAAAAA", out _));

        string secret = new('A', CallContract.LinkSecretLength);
        Assert.True(CallContract.TryDecodeLinkSecret(secret, out byte[] bytes));
        Assert.Equal(CallContract.LinkSecretBytes, bytes.Length);
        Assert.False(CallContract.TryDecodeLinkSecret(secret + "=", out _));
        Assert.False(CallContract.TryDecodeLinkSecret(secret[1..] + "+", out _));
        Assert.True(CallContract.IsMediaNodeName("media-1"));
        Assert.False(CallContract.IsMediaNodeName("Media_1"));
        Assert.False(CallContract.IsMediaNodeName(new string('a', CallContract.MaxMediaNodeNameLength + 1)));
    }

    /// <summary>The longest names of each set, the latest instant with nine fractional digits, the largest duration.</summary>
    private static CallCard WorstCard() => new()
    {
        CallId = Guid.AllBitsSet.ToString("D"),
        Kind = Longest<CallKind>("CallKind"),
        Outcome = Longest<CallOutcome>("CallOutcome"),
        StartedAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(Latest),
        DurationSeconds = uint.MaxValue,
    };

    /// <summary>The value of the proto enum whose wire name is the longest.</summary>
    private static T Longest<T>(string protoEnum)
        where T : struct, System.Enum =>
        (T)System.Enum.ToObject(typeof(T), FramesReflection.Descriptor.EnumTypes.Single(e => e.Name == protoEnum).Values.MaxBy(static v => v.Name.Length)!.Number);

    private static ChatMessage Message(CallCard? card)
    {
        var message = new ChatMessage { Id = Guid.AllBitsSet.ToString("D"), Kind = MessageKind.Call };
        if (card is not null)
        {
            message.Call = card;
        }

        return message;
    }

    private static int Length(ChatMessage message) => System.Text.Encoding.UTF8.GetByteCount(JsonFormatter.Default.Format(message));

    private static ChatMessageRecord WorstRecord(string body, int maxMentions, int maxReactions)
    {
        string emoji = new('\u0001', EmojiSet.MaxLength);
        int idsLeft = ChatOptions.MaxReactionUsersPerSummary;
        var reactions = new List<ReactionGroupRecord>(maxReactions);
        for (int i = 0; i < maxReactions; i++)
        {
            int take = Math.Min(ChatOptions.MaxReactionUsersPerEmoji, idsLeft);
            idsLeft -= take;
            reactions.Add(new ReactionGroupRecord(emoji, int.MaxValue, [.. Enumerable.Repeat(Guid.AllBitsSet, take)]));
        }

        return new ChatMessageRecord(
            Guid.AllBitsSet,
            Guid.AllBitsSet,
            long.MaxValue,
            long.MaxValue,
            Guid.AllBitsSet,
            Guid.AllBitsSet,
            body,
            null,
            Latest,
            null,
            ParentId: Guid.AllBitsSet,
            EditedAt: Latest,
            Mentions: maxMentions == 0 ? null : new MessageMentions([.. Enumerable.Repeat(Guid.AllBitsSet, maxMentions)], Everyone: true),
            Reactions: reactions,
            Thread: new ThreadSummaryRecord(int.MaxValue, long.MaxValue, Latest),
            DeletedByModerator: true);
    }

    private static void AssertNames<TEnum>(string protoEnum, JsonConverter converter)
        where TEnum : struct, System.Enum
    {
        var options = new JsonSerializerOptions { Converters = { converter } };
        string[] proto = [.. FramesReflection.Descriptor.EnumTypes.Single(e => e.Name == protoEnum).Values.Select(static v => v.Name)];
        string[] dto = [.. Enum.GetValues<TEnum>().Select(v => JsonSerializer.Serialize(v, options).Trim('"'))];
        Assert.Equal(proto, dto);
    }

    private static void AssertSameFields(MessageDescriptor descriptor, System.Type dto)
    {
        string[] proto = [.. descriptor.Fields.InFieldNumberOrder().Select(static f => f.JsonName).Order(StringComparer.Ordinal)];
        string[] properties = [.. dto.GetProperties().Select(static p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).Order(StringComparer.Ordinal)];
        Assert.Equal(proto, properties);
    }
}
