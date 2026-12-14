using System.Globalization;
using Yanki.Core.Calls;
using Yanki.Core.Conversations;
using Yanki.Core.Domain;
using Yanki.Realtime.Contracts;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.UnitTests.Calls;

/// <summary>
/// M5 (T10, m5-wave0-unify): the call card lives in its message's row in one stored form, so the read paths carry it
/// without a join or a change to their SQL. The form round-trips, stays inside its bounds (its shortest text is at least
/// the card's term of the one size formula, so the batches that measure body plus metadata count it), and the two wire
/// mappings send the card, never the stored text, with kind and outcome mapped by name.
/// </summary>
public sealed class CallCardFormTests
{
    private static readonly Guid Call = new("0193c8a1-b2c3-d4e5-f607-18293a4b5c6d");
    private static readonly DateTime Started = new(2026, 12, 14, 9, 0, 0, 123, DateTimeKind.Utc);

    [Fact]
    public void The_stored_form_round_trips_and_stays_inside_its_bounds()
    {
        var card = new CallCardRecord(Call, CallKind.Group, CallOutcome.Completed, Started, 754);
        string stored = CallCardForm.Encode(card);
        Assert.Equal("[1,\"0193c8a1b2c3d4e5f60718293a4b5c6d\",1,1,1797238800123,754]", stored);
        Assert.Equal(card, CallCardForm.Decode(stored));

        string shortest = CallCardForm.Encode(new CallCardRecord(Guid.Empty, CallKind.Direct, CallOutcome.Completed, DateTime.UnixEpoch, 0));
        string longest = CallCardForm.Encode(new CallCardRecord(Guid.AllBitsSet, CallKind.Meeting, CallOutcome.Failed, new DateTime(2286, 11, 20, 17, 46, 39, 999, DateTimeKind.Utc), int.MaxValue));
        Assert.Equal((CallCardForm.MinLength, CallCardForm.MaxLength), (shortest.Length, longest.Length));
        Assert.True(CallCardForm.MinLength >= MessageStateSize.CallCardUnits(hasCard: true));

        Assert.Throws<ArgumentException>(() => CallCardForm.Encode(card with { Outcome = CallOutcome.None }));
        Assert.Throws<ArgumentException>(() => CallCardForm.Encode(card with { DurationSeconds = -1 }));
        Assert.Null(CallCardForm.Decode(null));
        Assert.Null(CallCardForm.Decode("{\"note\":\"a metadata object of another message, not a card at all\"}"));
        Assert.Null(CallCardForm.Decode(stored.Replace("[1,", "[2,", StringComparison.Ordinal)));
        Assert.Null(CallCardForm.Decode(stored.Replace(",1,1,", ",1,0,", StringComparison.Ordinal)));
    }

    [Fact]
    public void Both_wire_mappings_send_the_card_by_name_and_never_the_stored_text()
    {
        foreach (CallKind kind in Enum.GetValues<CallKind>())
        {
            foreach (CallOutcome outcome in Enum.GetValues<CallOutcome>().Where(static o => o != CallOutcome.None))
            {
                var card = new CallCardRecord(Call, kind, outcome, Started, 0);
                ChatMessageRecord message = Message(CallCardForm.Encode(card), deleted: false);
                Assert.Equal(card, message.Call);

                Yanki.Protocol.V1.ChatMessage wire = ChatFrames.Message(message);
                Assert.Equal(string.Empty, wire.Metadata);
                Assert.Equal(
                    ("CALL_KIND_" + kind.ToString().ToUpperInvariant(), "CALL_OUTCOME_" + outcome.ToString().ToUpperInvariant()),
                    (ProtoName(wire.Call.Kind), ProtoName(wire.Call.Outcome)));
                Assert.Equal((Call.ToString("D"), 0u), (wire.Call.CallId, wire.Call.DurationSeconds));

                ChatMessageDto dto = ChatHttp.ToDto(message);
                Assert.Null(dto.Metadata);
                Assert.Equal((kind.ToString(), outcome.ToString(), Call, 0), (dto.Call!.Kind.ToString(), dto.Call.Outcome.ToString(), dto.Call.CallId, dto.Call.DurationSeconds));
            }
        }

        // Deleted: the delete empties the metadata column, and the card goes with it.
        ChatMessageRecord deleted = Message(null, deleted: true);
        Assert.Null(deleted.Call);
        Assert.Null(ChatFrames.Message(deleted).Call);
        Assert.Null(ChatHttp.ToDto(deleted).Call);

        // Any other message keeps its metadata and has no card.
        ChatMessageRecord text = Message("{\"a\":1}", deleted: false) with { Kind = MessageKind.Text };
        Assert.Null(text.Call);
        Assert.Equal("{\"a\":1}", ChatFrames.Message(text).Metadata);
        Assert.Equal("{\"a\":1}", ChatHttp.ToDto(text).Metadata);
    }

    private static string ProtoName<T>(T value)
        where T : struct, Enum =>
        Yanki.Protocol.V1.FramesReflection.Descriptor.EnumTypes.Single(static e => e.Name == typeof(T).Name)
            .FindValueByNumber(Convert.ToInt32(value, CultureInfo.InvariantCulture)).Name;

    private static ChatMessageRecord Message(string? metadata, bool deleted) => new(
        Guid.AllBitsSet,
        Guid.AllBitsSet,
        7,
        deleted ? 8 : 0,
        Guid.AllBitsSet,
        Guid.AllBitsSet,
        null,
        metadata,
        Started,
        deleted ? Started : null,
        Kind: MessageKind.Call);
}
