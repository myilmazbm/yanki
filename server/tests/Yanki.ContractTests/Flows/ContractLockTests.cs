using System.Text;
using Yanki.ContractTests.Flows.Runner;

namespace Yanki.ContractTests.Flows;

/// <summary>
/// T15's freeze rig on the server side (<see cref="ContractLock"/>): the lock holds, every frozen flow is one a runner
/// runs, and the check itself notices a changed fixture, proto and OpenAPI document, an unlisted fixture, and takes an
/// update made on purpose.
/// </summary>
public sealed class ContractLockTests
{
    private static readonly string RepositoryRoot = Path.GetFullPath(Path.Combine(Realtime.WsFixture.Directory, "..", "..", ".."));

    [Fact]
    public void TheV1LockHolds()
    {
        if (string.Equals(Environment.GetEnvironmentVariable(ContractLock.UpdateVariable), "1", StringComparison.Ordinal))
        {
            ContractLock.UpdateDigests(RepositoryRoot);
        }

        IReadOnlyList<string> problems = ContractLock.Check(RepositoryRoot);

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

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

            // The copy starts from a lock that holds: the update freezes the flows of the build's level that the lock does
            // not list yet (m4-level4's raise, before the lead's lock commit; nothing once that commit is in).
            ContractLock.UpdateDigests(copy);
            Assert.Empty(ContractLock.Check(copy));

            Append(copy, "api/fixtures/chat/send_ack_fanout.json", " ");
            Append(copy, "api/proto/yanki/v1/frames.proto", "// a new comment\n");
            Append(copy, "api/openapi/yanki.v1.json", "\n");
            File.WriteAllText(Path.Combine(copy, "api", "fixtures", "chat", "zz_new_flow.json"), "{}");
            File.WriteAllText(Path.Combine(copy, "api", "fixtures", "audit", "zz_new_vectors.json"), "{}");

            // An unlisted chat flow is a problem whatever its level (an M4 flow was "outside, M4" only until m4-level4).
            File.WriteAllText(Path.Combine(copy, "api", "fixtures", "chat", "zz_m4_flow.json"), """{"format":2,"featureLevel":4}""");
            File.WriteAllText(Path.Combine(copy, "api", "fixtures", "chat", "zz_m3_flow.json"), """{"format":2,"featureLevel":3}""");
            File.Delete(Path.Combine(copy, "api", "fixtures", "ws", "ping_pong.json"));

            IReadOnlyList<string> problems = ContractLock.Check(copy);

            Assert.Contains(problems, p => p.StartsWith("api/fixtures/chat/send_ack_fanout.json: frozen but changed", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.StartsWith("api/proto/yanki/v1/frames.proto: frozen but changed", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.StartsWith("api/openapi/yanki.v1.json: frozen but changed", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.StartsWith("api/fixtures/chat/zz_new_flow.json: neither frozen nor excluded", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.StartsWith("api/fixtures/audit/zz_new_vectors.json: neither frozen nor excluded", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.StartsWith("api/fixtures/ws/ping_pong.json: frozen but missing", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.StartsWith("api/fixtures/chat/zz_m3_flow.json: neither frozen nor excluded", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.StartsWith("api/fixtures/chat/zz_m4_flow.json: neither frozen nor excluded", StringComparison.Ordinal));
            Assert.Equal(8, problems.Count);

            // CRLF line ends are no change; the update rewrites the digests of what changed and freezes the unlisted flow of
            // the build's level (zz_m4_flow), never one of another level or another kind of fixture.
            string proto = Path.Combine(copy, "api", "proto", "yanki", "v1", "frames.proto");
            ContractLock.UpdateDigests(copy);
            File.WriteAllText(proto, File.ReadAllText(proto).Replace("\n", "\r\n", StringComparison.Ordinal));
            File.Delete(Path.Combine(copy, "api", "fixtures", "chat", "zz_m3_flow.json"));
            Assert.Equal(
                [
                    "api/fixtures/audit/zz_new_vectors.json: neither frozen nor excluded in api/fixtures/v1.lock.json (the lead decides which)",
                    "api/fixtures/chat/zz_new_flow.json: neither frozen nor excluded in api/fixtures/v1.lock.json (the lead decides which)",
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
