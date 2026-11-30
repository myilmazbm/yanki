using System.Globalization;
using System.Text.Json;
using Yanki.ContractTests.Flows.Runner;

namespace Yanki.ContractTests.Flows;

/// <summary>
/// The loss-audit digest of the flow runner (<see cref="FlowAudit"/>) against the shared vectors of
/// <c>api/fixtures/audit/digest_vectors.json</c>, and the <c>{{audit:…}}</c> producer on a small seed.
/// </summary>
public sealed class AuditDigestVectorTests
{
    private static readonly string VectorFile =
        Path.Combine(Path.GetDirectoryName(Realtime.WsFixture.Directory)!, "audit", "digest_vectors.json");

    [Fact]
    public void EveryVectorMatches()
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(VectorFile));
        List<JsonElement> cases = [.. document.RootElement.GetProperty("cases").EnumerateArray()];
        Assert.NotEmpty(cases);

        foreach (JsonElement vector in cases)
        {
            string name = vector.GetProperty("name").GetString()!;
            List<AuditRow> rows =
            [
                .. vector.GetProperty("rows").EnumerateArray().Select(r => new AuditRow(
                    long.Parse(r.GetProperty("seq").GetString()!, CultureInfo.InvariantCulture),
                    r.GetProperty("id").GetString()!,
                    long.Parse(r.GetProperty("rev").GetString()!, CultureInfo.InvariantCulture))),
            ];

            Assert.True(vector.GetProperty("text").GetString() == FlowAudit.Text(rows), $"{name}: text");
            Assert.True(vector.GetProperty("digest").GetString() == FlowAudit.Digest(rows), $"{name}: digest");
        }
    }

    [Fact]
    public void TheAuditProducerFollowsTheSeed()
    {
        // Revs of c1 in seed order: the reaction on 3 takes 1, the edit of 2 takes 2, the deletion of 3 takes 3.
        // bob sees from seq 2.
        using JsonDocument document = JsonDocument.Parse("""
            {"format":2,"description":"audit",
             "seed":{"users":["alice","bob"],"conversations":[{"name":"c1","type":"group","owner":"alice",
               "members":["alice",{"user":"bob","visibleFromSeq":2}],
               "messages":[{"sender":"alice","count":4}],
               "reactions":[{"seq":3,"user":"bob","emoji":"x"}],
               "edits":[{"seq":2,"body":"changed"}],
               "deleted":[3]}]},
             "steps":[{"actor":"alice","dir":"s2c","json":{"auditDigest":"{{audit:c1:bob:1:9}}"}}]}
            """);
        FlowFixture flow = FlowFixtureParser.ParseV2("audit.json", document.RootElement);
        var world = new FlowWorld { Seed = flow.Seed };
        for (long seq = 1; seq <= 4; seq++)
        {
            world.Messages[("c1", seq)] = Guid.Parse($"0190f0a1-0000-7000-8000-b0000000000{seq}");
        }

        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);

        // "2:…02:2\n3:…03:3\n4:…04:0\n": seq 1 is before bob's visibleFromSeq, toSeq 9 is cut at the seeded count.
        Assert.Equal(
            "d86a4d679b3340329b7f30477c3b58976d8885bd313d0c1cab0bec781dfa76ef",
            FlowMatcher.ResolveString("{{audit:c1:bob:1:9}}", world, bindings));

        // "1:…01:0\n2:…02:2\n3:…03:3\n": alice sees everything; toSeq 3 ends the range.
        Assert.Equal(
            "e589f645ab28bb11eeff889a8ae1e53e05c0b1e9663e0b70f32981e67729a095",
            FlowMatcher.ResolveString("{{audit:c1:alice:1:3}}", world, bindings));

        // No visible message in the range: the digest of the empty input.
        Assert.Equal(
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            FlowMatcher.ResolveString("{{audit:c1:bob:1:1}}", world, bindings));
    }
}
