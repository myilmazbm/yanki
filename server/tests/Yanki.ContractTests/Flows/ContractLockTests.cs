using System.Text;
using Xunit.Abstractions;
using Yanki.ContractTests.Flows.Runner;

namespace Yanki.ContractTests.Flows;

/// <summary>
/// T15's freeze rig on the server side (<see cref="ContractLock"/>): the lock holds, every frozen flow is one a runner
/// runs, and the check itself notices a changed fixture, proto and OpenAPI document, an unlisted fixture, and takes an
/// update made on purpose (digests only; a flow is frozen only by the second, explicit switch).
/// </summary>
public sealed class ContractLockTests(ITestOutputHelper output)
{
    private static readonly string RepositoryRoot = Path.GetFullPath(Path.Combine(Realtime.WsFixture.Directory, "..", "..", ".."));

    [Fact]
    public void TheV1LockHolds()
    {
        if (IsSet(ContractLock.UpdateVariable))
        {
            bool freeze = IsSet(ContractLock.FreezeVariable);
            IReadOnlyList<string> frozen = ContractLock.UpdateDigests(RepositoryRoot, freeze);
            output.WriteLine(freeze
                ? $"{ContractLock.LockPath}: digests rewritten; flows frozen by {ContractLock.FreezeVariable}: {(frozen.Count == 0 ? "none" : string.Join(", ", frozen))}"
                : $"{ContractLock.LockPath}: digests rewritten; no flow frozen (without {ContractLock.FreezeVariable}=1)");
            foreach (string flow in frozen)
            {
                output.WriteLine($"frozen: {flow}");
            }
        }

        IReadOnlyList<string> problems = ContractLock.Check(RepositoryRoot);

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    /// <summary>
    /// M5's flows (docs/protocol.md "M5 ekleri", the flow table), in <c>api/fixtures/chat</c> since m5-integration and
    /// run by both runners, deliberately not frozen yet: the level is still 4, and <c>m5-level5</c> freezes them in its own
    /// commit when it raises it (T16). That package's raise turns <see cref="The_M5_flows_are_deliberately_not_frozen_yet"/>
    /// red on purpose: it freezes the flows with the two switches and removes this list and the test.
    /// </summary>
    private static readonly Dictionary<string, string> NotFrozenYet = new(StringComparer.Ordinal)
    {
        ["m5_call_cancel"] = M5NotFrozen,
        ["m5_call_card_history"] = M5NotFrozen,
        ["m5_call_decline"] = M5NotFrozen,
        ["m5_call_group_ring"] = M5NotFrozen,
        ["m5_call_live_in_conversation"] = M5NotFrozen,
        ["m5_call_not_member"] = M5NotFrozen,
        ["m5_call_reconnect_ringing"] = M5NotFrozen,
        ["m5_call_ring_accept"] = M5NotFrozen,
        ["m5_call_ring_timeout"] = M5NotFrozen,
        ["m5_meeting_link_join"] = M5NotFrozen,
        ["m5_meeting_remove"] = M5NotFrozen,
        ["m5_meeting_webinar_viewer"] = M5NotFrozen,
        ["m5_push_subscription_revoke"] = M5NotFrozen,
    };

    private const string M5NotFrozen = "level 5 flow: frozen by m5-level5 with the level's raise (T16), not before";

    [Fact]
    public void The_M5_flows_are_deliberately_not_frozen_yet()
    {
        string fixturesRoot = Path.Combine(RepositoryRoot, "api", "fixtures");
        string chat = Path.Combine(fixturesRoot, "chat");
        List<string> m5 = [.. Directory.EnumerateFiles(chat, "m5_*.json").Select(Path.GetFileNameWithoutExtension).OfType<string>().Order(StringComparer.Ordinal)];
        Assert.Equal(NotFrozenYet.Keys.Order(StringComparer.Ordinal), m5);

        IReadOnlyList<string> frozen = ContractLock.FrozenFlowNames(RepositoryRoot);
        foreach (string name in m5)
        {
            string path = $"api/fixtures/chat/{name}.json";
            Assert.DoesNotContain(name, frozen);
            Assert.True(
                ContractLock.IsOutsideAboveBuildLevel(RepositoryRoot, path),
                $"{path}: the build's level reached the flow's ({NotFrozenYet[name]}): freeze it and remove it from this list");
        }
    }

    private static bool IsSet(string variable) =>
        string.Equals(Environment.GetEnvironmentVariable(variable), "1", StringComparison.Ordinal);

    [Fact]
    public void EveryFrozenFlowIsOneARunnerRuns()
    {
        string fixturesRoot = Path.Combine(RepositoryRoot, "api", "fixtures");
        foreach (string name in ContractLock.FrozenFlowNames(RepositoryRoot))
        {
            FlowFixture flow = FlowFixtureParser.Load(fixturesRoot, name);

            // T15: an internal flow tests the server, it is no contract; a frozen flow runs on the server host
            // (ContractFlowTests, FlowRunnerTests) or in the client core's harness, never "waiting".
            Assert.False(name.StartsWith("internal_", StringComparison.Ordinal), $"{name}: an internal flow is never frozen");
            Assert.True(
                FlowServerSupport.WhyNotRun(flow) is null or FlowServerSupport.ClientOnlyReason,
                $"{name}: frozen, but no runner runs it ({FlowServerSupport.WhyNotRun(flow)})");
        }
    }

    [Fact]
    public void TheCheckNoticesWhatChangedAndTakesAnUpdateMadeOnPurpose()
    {
        string copy = Path.Combine(Path.GetTempPath(), "yanki-contract-lock-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectory(Path.Combine(RepositoryRoot, "api"), Path.Combine(copy, "api"));

            // The copy starts from a lock that holds: the explicit freeze lists the flows of the build's level that the lock
            // does not list yet (m4-level4's raise, before the lead's lock commit; nothing once that commit is in).
            ContractLock.UpdateDigests(copy, freezeFlows: true);
            Assert.Empty(ContractLock.Check(copy));

            Append(copy, "api/fixtures/chat/send_ack_fanout.json", " ");
            Append(copy, "api/proto/yanki/v1/frames.proto", "// a new comment\n");
            Append(copy, "api/openapi/yanki.v1.json", "\n");
            File.WriteAllText(Path.Combine(copy, "api", "fixtures", "chat", "zz_new_flow.json"), "{}");
            File.WriteAllText(Path.Combine(copy, "api", "fixtures", "audit", "zz_new_vectors.json"), "{}");

            // An unlisted chat flow of the build's level or below is a problem (an M4 flow was "outside, M4" only until m4-level4).
            File.WriteAllText(
                Path.Combine(copy, "api", "fixtures", "chat", "zz_build_level_flow.json"),
                $$"""{"format":2,"featureLevel":{{Yanki.Core.Hosting.NodeFeatureLevel.Current}}}""");
            File.WriteAllText(Path.Combine(copy, "api", "fixtures", "chat", "zz_m3_flow.json"), """{"format":2,"featureLevel":3}""");

            // A flow of a coming level is outside until the build announces that level (m5-contracts): neither a problem nor
            // freezable, so a wave package adds its flow without touching the lock.
            File.WriteAllText(
                Path.Combine(copy, "api", "fixtures", "chat", "zz_next_level_flow.json"),
                $$"""{"format":2,"featureLevel":{{Yanki.Core.Hosting.NodeFeatureLevel.Current + 1}}}""");
            File.Delete(Path.Combine(copy, "api", "fixtures", "ws", "ping_pong.json"));

            IReadOnlyList<string> problems = ContractLock.Check(copy);

            Assert.Contains(problems, p => p.StartsWith("api/fixtures/chat/send_ack_fanout.json: frozen but changed", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.StartsWith("api/proto/yanki/v1/frames.proto: frozen but changed", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.StartsWith("api/openapi/yanki.v1.json: frozen but changed", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.StartsWith("api/fixtures/chat/zz_new_flow.json: neither frozen nor excluded", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.StartsWith("api/fixtures/audit/zz_new_vectors.json: neither frozen nor excluded", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.StartsWith("api/fixtures/ws/ping_pong.json: frozen but missing", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.StartsWith("api/fixtures/chat/zz_m3_flow.json: neither frozen nor excluded", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.StartsWith("api/fixtures/chat/zz_build_level_flow.json: neither frozen nor excluded", StringComparison.Ordinal));
            Assert.Equal(8, problems.Count);

            // CRLF line ends are no change; the ordinary update rewrites the digests of what changed and freezes nothing: the
            // unlisted flow of the build's level stays a problem whose message names both ways out.
            const string Freeze = " (the lead freezes it with YANKI_UPDATE_CONTRACT_LOCK=1 and YANKI_FREEZE_CONTRACT_FLOWS=1, or excludes it by hand with a reason)";
            const string ByHand = " (the lead lists it by hand: frozen, or excluded with a reason)";
            string proto = Path.Combine(copy, "api", "proto", "yanki", "v1", "frames.proto");
            Assert.Empty(ContractLock.UpdateDigests(copy));
            File.WriteAllText(proto, File.ReadAllText(proto).Replace("\n", "\r\n", StringComparison.Ordinal));
            Assert.Equal(
                [
                    "api/fixtures/audit/zz_new_vectors.json: neither frozen nor excluded in api/fixtures/v1.lock.json" + ByHand,
                    "api/fixtures/chat/zz_build_level_flow.json: neither frozen nor excluded in api/fixtures/v1.lock.json" + Freeze,
                    "api/fixtures/chat/zz_m3_flow.json: neither frozen nor excluded in api/fixtures/v1.lock.json" + ByHand,
                    "api/fixtures/chat/zz_new_flow.json: neither frozen nor excluded in api/fixtures/v1.lock.json" + ByHand,
                    "api/fixtures/ws/ping_pong.json: frozen but missing (a frozen flow or file is never removed in v1)",
                ],
                ContractLock.Check(copy).Order(StringComparer.Ordinal));

            // The explicit freeze lists the unlisted flow of the build's level and names it, never one of another level (below
            // it or above it) or another kind of fixture.
            Assert.Equal(["api/fixtures/chat/zz_build_level_flow.json"], ContractLock.UpdateDigests(copy, freezeFlows: true));
            File.Delete(Path.Combine(copy, "api", "fixtures", "chat", "zz_m3_flow.json"));
            Assert.Equal(
                [
                    "api/fixtures/audit/zz_new_vectors.json: neither frozen nor excluded in api/fixtures/v1.lock.json" + ByHand,
                    "api/fixtures/chat/zz_new_flow.json: neither frozen nor excluded in api/fixtures/v1.lock.json" + ByHand,
                    "api/fixtures/ws/ping_pong.json: frozen but missing (a frozen flow or file is never removed in v1)",
                ],
                ContractLock.Check(copy).Order(StringComparer.Ordinal));
        }
        finally
        {
            Directory.Delete(copy, recursive: true);
        }
    }

    private static void Append(string root, string path, string text) =>
        File.AppendAllText(Path.Combine(root, path), text, new UTF8Encoding(false));

    private static void CopyDirectory(string from, string to)
    {
        foreach (string directory in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, directory)));
        }

        Directory.CreateDirectory(to);
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
        }
    }
}
