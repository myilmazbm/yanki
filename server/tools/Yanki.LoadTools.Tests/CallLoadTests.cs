#pragma warning disable CS0436 // LoadSessionTokens is compiled into this project and into both tools on purpose.
using System.Text;
using Yanki.Tools.Shared;
using Yanki.WsLoad;

namespace Yanki.LoadTools.Tests;

/// <summary>
/// M5 (m5-measure-load): what the call load reads off the wire, and the second device's session. A codec that missed the
/// hint or the card would make every call of the load fail its ring or card check against a server that is right; a
/// device-0 token that changed would make every seeded session unusable.
/// </summary>
public sealed class CallLoadTests
{
    [Fact]
    public void A_call_hint_is_read_with_its_states_by_name_or_number()
    {
        var view = new ServerFrameView();
        FrameCodec.Decode(Encoding.UTF8.GetBytes(
            """{"callHint":{"callId":"0193c2a4-0000-7000-8000-000000000001","conversationId":"0193c2a4-0000-7000-8000-000000000002","kind":"CALL_KIND_DIRECT","state":"CALL_STATE_RINGING","version":"3","ringRemainingMs":29000,"ownState":"CALL_PARTICIPANT_STATE_RINGING"}}"""), view);
        Assert.Equal(FrameKind.CallHint, view.Kind);
        Assert.Equal(Guid.Parse("0193c2a4-0000-7000-8000-000000000002"), view.ConversationId);
        Assert.Equal(1, view.CallState);
        Assert.Equal(1, view.CallOwnState);
        Assert.Equal(0, view.CallOutcome);
        Assert.Equal(29_000, view.CallRingRemainingMs);
        Assert.Equal(Guid.Empty, view.CallSeatRequestId);

        FrameCodec.Decode(Encoding.UTF8.GetBytes(
            """{"callHint":{"callId":"0193c2a4-0000-7000-8000-000000000001","conversationId":"0193c2a4-0000-7000-8000-000000000002","state":3,"outcome":"CALL_OUTCOME_CANCELLED","seatRequestId":"0193c2a4-0000-7000-8000-000000000009"}}"""), view);
        Assert.Equal(3, view.CallState);
        Assert.Equal(0, view.CallOwnState);
        Assert.Equal(4, view.CallOutcome);
        Assert.Equal(-1, view.CallRingRemainingMs);
        Assert.Equal(Guid.Parse("0193c2a4-0000-7000-8000-000000000009"), view.CallSeatRequestId);
    }

    [Fact]
    public void A_call_card_is_told_from_an_ordinary_message()
    {
        var view = new ServerFrameView();
        FrameCodec.Decode(Encoding.UTF8.GetBytes(
            """{"messageAppended":{"message":{"id":"0193c2a4-0000-7000-8000-000000000003","conversationId":"0193c2a4-0000-7000-8000-000000000002","seq":"7","kind":"MESSAGE_KIND_CALL","call":{"callId":"0193c2a4-0000-7000-8000-000000000001","kind":"CALL_KIND_DIRECT","outcome":"CALL_OUTCOME_COMPLETED"}}}}"""), view);
        Assert.Equal(FrameKind.MessageAppended, view.Kind);
        Assert.True(view.CallCard);
        Assert.Equal(7, view.Seq);

        FrameCodec.Decode(Encoding.UTF8.GetBytes(
            """{"messageAppended":{"message":{"id":"0193c2a4-0000-7000-8000-000000000004","conversationId":"0193c2a4-0000-7000-8000-000000000002","seq":"8","body":"hello"}}}"""), view);
        Assert.False(view.CallCard);
    }

    [Fact]
    public void A_late_end_of_the_previous_call_in_the_dm_is_not_the_next_calls()
    {
        // docs/m5-measurements.md section 24, the second attempt: a call of the DM rang out (MISSED), the next call of the
        // same DM started, and the ring stop of the first (docs/m5-plan.md P70 b) arrived during the second.
        LoadOptions options = LoadOptions.Parse(["--endpoints", "ws://127.0.0.1:1/ws"], TextWriter.Null)!;
        using var invoker = new HttpMessageInvoker(new SocketsHttpHandler());
        var context = new RunContext(options, new RunMetrics("call-id"), [], invoker);
        var traffic = new CallTraffic(options, context);
        var a = new VirtualClient(1, "a", context);
        var b = new VirtualClient(2, "b", context);
        var dm = Guid.Parse("0193c2a4-0000-7000-8000-000000000002");
        var first = Guid.Parse("0193c2a4-0000-7000-8000-000000000011");
        var second = Guid.Parse("0193c2a4-0000-7000-8000-000000000012");
        var view = new ServerFrameView();
        void Hint(VirtualClient to, Guid call, string state, string own, string? outcome = null)
        {
            string end = outcome is null ? string.Empty : $",\"outcome\":\"{outcome}\"";
            FrameCodec.Decode(Encoding.UTF8.GetBytes(
                $"{{\"callHint\":{{\"callId\":\"{call:D}\",\"conversationId\":\"{dm:D}\",\"kind\":\"CALL_KIND_DIRECT\",\"state\":\"{state}\",\"version\":\"5\",\"ownState\":\"{own}\"{end}}}}}"), view);
            traffic.OnHint(to, view, 1);
        }

        CallTraffic.CallRun missed = traffic.Register(dm, a, b, plan: 3, intended: 1, steady: true);
        missed.Started(first);
        Hint(b, first, "CALL_STATE_RINGING", "CALL_PARTICIPANT_STATE_RINGING");
        Hint(a, first, "CALL_STATE_ENDED", "CALL_PARTICIPANT_STATE_LEFT", "CALL_OUTCOME_MISSED");
        Hint(b, first, "CALL_STATE_ENDED", "CALL_PARTICIPANT_STATE_MISSED", "CALL_OUTCOME_MISSED");
        Assert.Equal(2, missed.Outcome);
        traffic.Finish(missed);

        // The next call: its ring hint comes before its 201 (it names the run's call), then the late stop of the first.
        CallTraffic.CallRun answered = traffic.Register(dm, b, a, plan: 0, intended: 2, steady: true);
        Hint(a, second, "CALL_STATE_RINGING", "CALL_PARTICIPANT_STATE_RINGING");
        answered.Started(second);
        Hint(b, first, "CALL_STATE_ENDED", "CALL_PARTICIPANT_STATE_MISSED", "CALL_OUTCOME_MISSED");

        Assert.Equal(0, answered.Outcome);
        Assert.Equal(0, answered.EndedBeforeHangUp);
        Assert.All(answered.EndedAt, at => Assert.Equal(0, at));
        Assert.Equal(1, traffic.HintsForAnotherCall);
        Assert.Equal((second, first, 3, 2), Assert.Single(traffic.FirstHintsForAnotherCall));
    }

    [Fact]
    public void The_first_device_keeps_its_token_and_the_second_has_its_own()
    {
        byte[] secret = Encoding.UTF8.GetBytes(new string('s', 40));
        Assert.Equal(LoadSessionTokens.DeriveToken(secret, 12), LoadSessionTokens.DeriveToken(secret, 12, 0));
        Assert.NotEqual(LoadSessionTokens.DeriveToken(secret, 12), LoadSessionTokens.DeriveToken(secret, 12, 1));
        Assert.NotEqual(LoadSessionTokens.DeriveToken(secret, 12, 1), LoadSessionTokens.DeriveToken(secret, 13, 1));
    }
}
