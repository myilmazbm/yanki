using System.Text.Json;
using Yanki.Server.Endpoints.Ops;

namespace Yanki.UnitTests.Operations;

/// <summary>
/// The edges of the intake's scrubber that the host test does not reach: what must survive (ids, code identifiers) and
/// the bounds (length, context size).
/// </summary>
public sealed class ClientErrorScrubberTests
{
    [Fact]
    public void Ids_and_code_identifiers_survive_and_every_field_is_bounded()
    {
        const string Id = "0190f0a1-0000-7000-8000-000000000001";
        string message = ClientErrorScrubber.Message($"conversation {Id} failed in handleIncomingMessageAndUpdateTheTimeline\r\nnext line");
        Assert.Equal($"conversation {Id} failed in handleIncomingMessageAndUpdateTheTimeline  next line", message);

        Assert.Equal(ClientErrorScrubber.MaxMessageLength, ClientErrorScrubber.Message(new string('x', 10_000)).Length);
        Assert.Null(ClientErrorScrubber.AppVersion("1.0 <script>"));

        using JsonDocument large = JsonDocument.Parse(
            "{" + string.Join(',', Enumerable.Range(0, 30).Select(static i => $"\"k{i}\":\"{new string('v', 200)}\"")) + "}");
        Assert.Equal("""{"truncated":true}""", ClientErrorScrubber.Context(large.RootElement));
    }
}
