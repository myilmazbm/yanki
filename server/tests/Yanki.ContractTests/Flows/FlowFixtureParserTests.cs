using System.Text.Json;

namespace Yanki.ContractTests.Flows;

/// <summary>
/// The v2 parser reads every golden flow: the nine v1 files unchanged (normalised to one actor) and
/// the M2 flows of <c>api/fixtures/chat</c>. Executing the flows against a host is the runner's job;
/// here a fixture that a runner could only misread fails before any runner exists.
/// </summary>
public sealed class FlowFixtureParserTests
{
    private static readonly string FixturesRoot = Path.GetDirectoryName(Realtime.WsFixture.Directory)!;

    private static readonly string[] V1Names =
    [
        "already_authenticated", "bad_version", "bye", "handshake_ok", "hello_required",
        "ping_pong", "reconnect_on_drain", "session_revoked", "unauthenticated",
    ];

    [Fact]
    public void EveryFlowParses()
    {
        IReadOnlyList<FlowLoad> loads = FlowFixtureParser.LoadEach(FixturesRoot);
        Assert.True(loads.All(l => l.Error is null), string.Join(Environment.NewLine, loads.Where(l => l.Error is not null).Select(l => l.Error!.Message)));
        List<FlowFixture> flows = [.. loads.Select(l => l.Flow!)];

        Assert.Equal(V1Names, flows.Where(f => f.Format == 1).Select(f => f.Name));
        Assert.Contains(flows, f => f.Format == 2);
        Assert.All(flows, f => Assert.False(string.IsNullOrWhiteSpace(f.Description), f.Name));
    }

    [Fact]
    public void V1FixturesBecomeSingleActorFlows()
    {
        Dictionary<string, FlowFixture> flows = Parsed()
            .Where(f => f.Format == 1)
            .ToDictionary(f => f.Name, StringComparer.Ordinal);

        FlowFixture drain = flows["reconnect_on_drain"];
        Assert.Equal([FlowFixture.V1Actor], drain.Actors.Keys);
        Assert.Contains(drain.Steps, s => s is { Dir: "server-action", Action: "drain", Actor: null });
        FlowStep last = drain.Steps[^1];
        Assert.Equal(("s2c", FlowFixture.V1Actor, 1001), (last.Dir, last.Actor, last.CloseCode));

        Assert.Contains(flows["session_revoked"].Steps, s => s is { Action: "revoke-session", Actor: FlowFixture.V1Actor });
        Assert.Null(flows["bad_version"].ClientActor);
        Assert.Equal(FlowFixture.V1Actor, flows["handshake_ok"].ClientActor);
    }

    [Fact]
    public void ChatFlowsNameOnlyDeclaredActorsAndSeededState()
    {
        foreach (FlowFixture flow in Parsed().Where(f => f.Format == 2))
        {
            Assert.All(flow.Steps, s => Assert.True(s.Actor is null || flow.Actors.ContainsKey(s.Actor), $"{flow.Name}: {s.Actor}"));
            Assert.All(flow.Actors.Values, u => Assert.Contains(u!, flow.Seed.Users));
        }
    }

    [Fact]
    public void M3VocabularyParses()
    {
        Dictionary<string, FlowFixture> flows = Parsed()
            .Where(f => f.Format == 2)
            .ToDictionary(f => f.Name, StringComparer.Ordinal);

        // Root: featureLevel and serverReplay; an M2 flow writes no level (0) and keeps server replay.
        Assert.Equal(FlowFixture.DefaultFeatureLevel, flows["send_ack_fanout"].FeatureLevel);
        Assert.True(flows["send_ack_fanout"].ServerReplay);
        Assert.Equal(3, flows["teams_lifecycle"].FeatureLevel);
        Assert.False(flows["m3_old_node_holds_ops"].ServerReplay);
        Assert.All(flows.Values.Where(f => !f.ServerReplay), f => Assert.Equal(3, f.FeatureLevel));

        // Teams: one owner at least, the General channel with the team's members, a private channel inside the team.
        FlowSeed privateMembers = flows["channel_private_members"].Seed;
        FlowSeedTeam team = Assert.Single(privateMembers.Teams);
        Assert.Contains(team.Members, m => m is { User: "alice", Role: "owner" });
        FlowSeedConversation general = privateMembers.Conversations.Single(c => c.General);
        Assert.Equal(("channel", "t1", (string?)null), (general.Type, general.Team, general.Title));
        Assert.Equal("private", privateMembers.Conversations.Single(c => c.Name == "pc").Visibility);

        // Users as objects: defaults, and an inactive user is no default actor.
        FlowFixture directory = flows["users_directory"];
        Assert.Contains(directory.Seed.UserDetails, u => u is { Name: "cagla", Upn: "cagla.sen@corp.example", Active: true });
        Assert.Contains(directory.Seed.UserDetails, u => u is { Name: "bob", DisplayName: "Bora Kaya", Upn: "bob@corp.example" });
        Assert.Contains("dave", directory.Seed.Users);
        Assert.DoesNotContain("dave", directory.Actors.Keys);

        // Replies, reactions, age.
        FlowSeedConversation thread = flows["thread_page_http"].Seed.Conversations.Single();
        Assert.Equal([null, 1L, null, 1L], thread.Messages.Select(m => m.Parent));
        Assert.Equal(7, thread.MessageCount);
        Assert.Equal(8, flows["reaction_my_reactions_http"].Seed.Conversations.Single().Reactions.Count);
        Assert.Equal(3600, flows["edit_window"].Seed.Conversations.Single().Messages[0].AgeSeconds);
        Assert.Equal(0.001, flows["reaction_budget"].Limits["userReactionPerSecond"]);

        // Steps: queued c2s, client-only steps, the new server actions.
        FlowFixture oldNode = flows["m3_old_node_holds_ops"];
        Assert.Contains(oldNode.Steps, s => s is { Dir: "c2s", Queued: true });
        Assert.Contains(oldNode.Steps, s => s is { Dir: "client-action", ClientOnly: true });
        Assert.Contains(oldNode.Steps, s => s is { Dir: "client-expect", ClientOnly: true });
        Assert.Contains(flows["search_wire"].Steps, s => s is { Dir: "server-action", Action: "index-sync" });
        Assert.Contains(flows["m2_unavailable_retry"].Steps, s => s is { Action: "unavailable-next", Actor: "alice" });
        Assert.Contains(flows["internal_sequencer_gap_fill"].Steps, s => s is { Action: "lose-next-live", Actor: "bob" });

        // Placeholders: a producer in an expectation key, {{exact}}, {{team:x}}.
        Assert.Contains(flows["thread_reply_send"].Steps, s => s.Raw.GetRawText().Contains("\"{{exact}}\"", StringComparison.Ordinal));
        Assert.Contains(flows["channel_private_members"].Steps, s => s.Raw.GetRawText().Contains("{{team:t1}}", StringComparison.Ordinal));
        Assert.Contains(flows["reaction_my_reactions_http"].Steps, s => s.Raw.GetRawText().Contains("\"{{msg:c1:1}}\":", StringComparison.Ordinal));
    }

    public static TheoryData<string, string, string> BadFlows => new()
    {
        { "unknown actor", """{"steps":[{"actor":"zed","dir":"barrier"}]}""", "unknown actor" },
        { "unknown placeholder", """{"steps":[{"actor":"alice","dir":"c2s","json":{"x":"{{nope:1}}"}}]}""", "unknown placeholder" },
        { "ref before bind", """{"steps":[{"actor":"alice","dir":"c2s","json":{"x":"{{ref:m}}"}}]}""", "before its bind" },
        { "unseeded message", """{"steps":[{"actor":"alice","dir":"c2s","json":{"x":"{{msg:c1:3}}"}}]}""", "not a seeded message" },
        { "matcher token sent", """{"steps":[{"actor":"alice","dir":"c2s","json":{"x":"{{absent}}"}}]}""", "only appear in an expectation" },
        { "unknown conversation key", """{"steps":[{"actor":"alice","dir":"c2s","json":{"since":{"{{conv:zz}}":"0"}}}]}""", "unknown conversation" },
        { "two s2c forms", """{"steps":[{"actor":"alice","dir":"s2c","json":{},"close":{"code":1000}}]}""", "exactly one" },
        { "unknown limit", """{"limits":{"nope":1},"steps":[{"actor":"alice","dir":"barrier"}]}""", "unknown limit" },
        { "actor action without actor", """{"steps":[{"dir":"server-action","action":"pause-replay"}]}""", "needs an \"actor\"" },
        { "unavailable without actor", """{"steps":[{"dir":"server-action","action":"unavailable-next"}]}""", "needs an \"actor\"" },
        { "bad feature level", """{"featureLevel":"3"}""", "\"featureLevel\" must be" },
        { "negative feature level", """{"featureLevel":-1}""", "\"featureLevel\" must be a non-negative integer" },
        { "fractional feature level", """{"featureLevel":2.5}""", "\"featureLevel\" must be a non-negative integer" },
        { "fractional age", """{"seed":{"users":["alice"],"conversations":[{"name":"c1","type":"group","owner":"alice","members":["alice"],"messages":[{"sender":"alice","count":1,"ageSeconds":1.5}]}]}}""", "\"ageSeconds\" must be a non-negative integer" },
        { "negative age", """{"seed":{"users":["alice"],"conversations":[{"name":"c1","type":"group","owner":"alice","members":["alice"],"messages":[{"sender":"alice","count":1,"ageSeconds":-1}]}]}}""", "\"ageSeconds\" must be a non-negative integer" },
        { "client-action without body", """{"clientActor":"alice","steps":[{"actor":"alice","dir":"client-action","json":{}}]}""", "one member" },
        { "client-action with two bodies", """{"clientActor":"alice","steps":[{"actor":"alice","dir":"client-action","json":{"ping":{},"bye":{}}}]}""", "one member" },
        { "fractional burst", """{"limits":{"userManageBurst":1.5},"steps":[{"actor":"alice","dir":"barrier"}]}""", "must be a positive integer" },
        { "audit sent", """{"steps":[{"actor":"alice","dir":"c2s","json":{"x":"{{audit:c1:alice:1:2}}"}}]}""", "only appear in an expectation" },
        { "audit of unknown conversation", """{"steps":[{"actor":"alice","dir":"s2c","json":{"x":"{{audit:zz:alice:1:2}}"}}]}""", "unknown conversation" },
        { "audit of non-member", """{"seed":{"users":["alice","bob","carol"],"conversations":[{"name":"c1","type":"group","owner":"alice","members":["alice","bob"],"messages":[{"sender":"alice","count":2}]}]},"steps":[{"actor":"alice","dir":"s2c","json":{"x":"{{audit:c1:carol:1:2}}"}}]}""", "not a member" },
        { "audit from seq 0", """{"steps":[{"actor":"alice","dir":"s2c","json":{"x":"{{audit:c1:alice:0:2}}"}}]}""", "1 <= fromSeq <= toSeq" },
        { "audit from after to", """{"steps":[{"actor":"alice","dir":"s2c","json":{"x":"{{audit:c1:alice:3:2}}"}}]}""", "1 <= fromSeq <= toSeq" },
        { "audit without range", """{"steps":[{"actor":"alice","dir":"s2c","json":{"x":"{{audit:c1:alice:1}}"}}]}""", "must be {{audit:" },
        { "team without owner", """{"seed":{"users":["alice","bob"],"teams":[{"name":"t","members":["alice","bob"]}],"conversations":[{"name":"g","type":"channel","team":"t","general":true,"members":["alice","bob"]}]}}""", "at least one owner" },
        { "team without general", """{"seed":{"users":["alice","bob"],"teams":[{"name":"t","members":[{"user":"alice","role":"owner"}]}],"conversations":[]}}""", "exactly one General" },
        { "general members differ", """{"seed":{"users":["alice","bob"],"teams":[{"name":"t","members":[{"user":"alice","role":"owner"},"bob"]}],"conversations":[{"name":"g","type":"channel","team":"t","general":true,"members":["alice"]}]}}""", "the team's members" },
        { "general with title", """{"seed":{"users":["alice"],"teams":[{"name":"t","members":[{"user":"alice","role":"owner"}]}],"conversations":[{"name":"g","type":"channel","team":"t","general":true,"title":"x","members":["alice"]}]}}""", "no \"title\"" },
        { "channel member outside team", """{"seed":{"users":["alice","bob"],"teams":[{"name":"t","members":[{"user":"alice","role":"owner"}]}],"conversations":[{"name":"g","type":"channel","team":"t","general":true,"members":["alice"]},{"name":"c","type":"channel","team":"t","members":["alice","bob"]}]}}""", "not a member of team" },
        { "team on a group", """{"seed":{"users":["alice"],"conversations":[{"name":"c","type":"group","owner":"alice","team":"t","members":["alice"]}]}}""", "belong to a channel" },
        { "inactive actor", """{"seed":{"users":["alice",{"name":"bob","active":false}]},"actors":{"b":{"user":"bob"}},"steps":[{"actor":"b","dir":"barrier"}]}""", "inactive user" },
        { "reply to a reply", """{"seed":{"users":["alice"],"conversations":[{"name":"c1","type":"group","owner":"alice","members":["alice"],"messages":[{"sender":"alice","count":1},{"sender":"alice","count":1,"parent":1},{"sender":"alice","count":1,"parent":2}]}]}}""", "not an earlier seeded root" },
        { "reaction on unseeded seq", """{"seed":{"users":["alice"],"conversations":[{"name":"c1","type":"group","owner":"alice","members":["alice"],"reactions":[{"seq":1,"user":"alice","emoji":"x"}]}]}}""", "unseeded seq" },
        { "unknown team placeholder", """{"steps":[{"actor":"alice","dir":"c2s","json":{"x":"{{team:t9}}"}}]}""", "unknown team" },
        { "exact outside expectation", """{"steps":[{"actor":"alice","dir":"c2s","json":{"{{exact}}":true}}]}""", "only appear in an expectation" },
        { "exact as a value", """{"steps":[{"actor":"alice","dir":"s2c","json":{"x":"{{exact}}"}}]}""", "unknown placeholder" },
        { "queued s2c", """{"steps":[{"actor":"alice","dir":"s2c","queued":true,"json":{}}]}""", "only a c2s step" },
        { "client step of another actor", """{"clientActor":"alice","steps":[{"actor":"bob","dir":"client-expect","quiet":true}]}""", "must be the clientActor's" },
        { "view with seq and clientMsgId", """{"clientActor":"alice","steps":[{"actor":"alice","dir":"client-expect","view":{"conversation":"c1","seq":1,"clientMsgId":"x","expect":{}}}]}""", "not both" },
        { "view of unknown conversation", """{"clientActor":"alice","steps":[{"actor":"alice","dir":"client-expect","view":{"conversation":"zz","expect":{}}}]}""", "unknown conversation" },

        // M4 ("M4 ekleri"): the text body and headers of an http step, scan-settle's verdict.
        { "json and body", """{"steps":[{"actor":"alice","dir":"http","request":{"method":"PUT","path":"/x","json":{},"body":{"text":"a"}},"response":{"status":204}}]}""", "not both" },
        { "body without text", """{"steps":[{"actor":"alice","dir":"http","request":{"method":"PUT","path":"/x","body":{"bytes":"a"}},"response":{"status":204}}]}""", "must be {\"text\"" },
        { "upper-case request header", """{"steps":[{"actor":"alice","dir":"http","request":{"method":"GET","path":"/x","headers":{"Range":"bytes=0-1"}},"response":{"status":206}}]}""", "must be lower case" },
        { "json and text response", """{"steps":[{"actor":"alice","dir":"http","request":{"method":"GET","path":"/x"},"response":{"status":200,"json":{},"text":"a"}}]}""", "not both" },
        { "unknown verdict", """{"steps":[{"dir":"server-action","action":"scan-settle","verdict":"maybe"}]}""", "\"verdict\" must be" },
        { "verdict elsewhere", """{"steps":[{"dir":"server-action","action":"drain","verdict":"clean"}]}""", "belongs to scan-settle" },
        { "file-policy without its value", """{"steps":[{"dir":"server-action","action":"file-policy","unscannedDownloadAllowed":"yes"}]}""", "file-policy needs" },
        { "policy value elsewhere", """{"steps":[{"dir":"server-action","action":"scan-settle","unscannedDownloadAllowed":true}]}""", "belongs to file-policy" },

        // M5 ("M5 ekleri"): ring-expire and media-event, and the push knob.
        { "call elsewhere", """{"steps":[{"dir":"server-action","action":"drain","call":"x"}]}""", "belongs to ring-expire and media-event" },
        { "media-event without event", """{"steps":[{"dir":"server-action","action":"media-event","call":"x"}]}""", "media-event needs \"event\"" },
        { "media-event without call", """{"steps":[{"dir":"server-action","action":"media-event","event":"room-finished"}]}""", "media-event needs \"call\"" },
        { "participant event without user", """{"steps":[{"dir":"server-action","action":"media-event","event":"participant-left","call":"x"}]}""", "needs \"user\"" },
        { "room-finished with user", """{"steps":[{"dir":"server-action","action":"media-event","event":"room-finished","call":"x","user":"alice"}]}""", "takes no \"user\"" },
        { "media-event of unknown user", """{"steps":[{"dir":"server-action","action":"media-event","event":"participant-joined","call":"x","user":"zed"}]}""", "unknown user" },
        { "call before its bind", """{"steps":[{"dir":"server-action","action":"ring-expire","call":"{{ref:c}}"}]}""", "before its bind" },
        { "push knob not 1", """{"limits":{"webPushEnabled":2},"steps":[{"actor":"alice","dir":"barrier"}]}""", "written only as 1" },
    };

    public static TheoryData<string, string> GoodFlows => new()
    {
        { "no feature level", """{}""" },
        { "feature level 0", """{"featureLevel":0}""" },
        { "age 0", """{"seed":{"users":["alice"],"conversations":[{"name":"c1","type":"group","owner":"alice","members":["alice"],"messages":[{"sender":"alice","count":1,"ageSeconds":0}]}]}}""" },
        { "client-action with one body", """{"clientActor":"alice","steps":[{"actor":"alice","dir":"client-action","json":{"ping":{}}}]}""" },
        { "management bucket", """{"limits":{"userManageBurst":2,"userManagePerMinute":0.5,"userReactionPerSecond":0.001},"steps":[{"actor":"alice","dir":"barrier"}]}""" },
        { "audit expected", """{"steps":[{"actor":"alice","dir":"s2c","json":{"x":"{{audit:c1:bob:1:2}}"}},{"actor":"alice","dir":"http","request":{"method":"GET","path":"/x"},"response":{"status":200,"json":{"digest":"{{audit:c1:alice:2:9}}"}}}]}""" },
        { "m5 ring-expire and media-event", """{"featureLevel":5,"limits":{"ringMaxMembers":2,"maxCallParticipants":3,"userCallStartBurst":1,"userCallStartPerMinute":0.5,"webPushEnabled":1},"steps":[{"actor":"alice","dir":"http","request":{"method":"POST","path":"/api/v1/conversations/{{conv:c1}}/calls","json":{"requestId":"0190f0a1-0000-7000-8000-000000000001","mode":"ring"}},"response":{"status":201,"json":{"call":{"id":"{{bind:call}}"}}}},{"dir":"server-action","action":"media-event","event":"participant-joined","call":"{{ref:call}}","user":"alice"},{"dir":"server-action","action":"ring-expire","call":"{{ref:call}}"},{"dir":"server-action","action":"ring-expire"},{"dir":"server-action","action":"media-event","event":"room-finished","call":"{{ref:call}}"}]}""" },
        { "m4 text body and scan-settle", """{"featureLevel":4,"steps":[{"actor":"alice","dir":"http","request":{"method":"PUT","path":"/x","headers":{"content-digest":"sha-256=:x:"},"body":{"text":"hello"}},"response":{"status":204}},{"dir":"server-action","action":"scan-settle","verdict":"harmful"},{"actor":"alice","dir":"http","request":{"method":"GET","path":"/x","headers":{"range":"bytes=0-1"}},"response":{"status":206,"text":"he"}}]}""" },
    };

    [Theory]
    [MemberData(nameof(GoodFlows))]
    public void AcceptsTheM3Additions(string label, string overlay)
    {
        using JsonDocument document = JsonDocument.Parse(Compose(overlay));

        FlowFixture flow = FlowFixtureParser.ParseV2($"{label}.json", document.RootElement);

        Assert.Equal(document.RootElement.TryGetProperty("featureLevel", out JsonElement level) ? level.GetInt32() : 0, flow.FeatureLevel);
    }

    [Fact]
    public void RateKnobsAreRealAndMapOntoTheOptionsAsWritten()
    {
        using JsonDocument document = JsonDocument.Parse(Compose("""{"limits":{"userManageBurst":3,"userManagePerMinute":0.5,"userCreatePerMinute":1.5,"userReactionPerSecond":0.25},"steps":[{"actor":"alice","dir":"barrier"}]}"""));

        FlowFixture flow = FlowFixtureParser.ParseV2("manage.json", document.RootElement);
        var teams = new Yanki.Core.Configuration.TeamsOptions();
        var chat = new Yanki.Core.Configuration.ChatOptions();
        var realtime = new Yanki.Realtime.Configuration.RealtimeOptions();
        Runner.FlowLimits.Apply(flow.Limits, teams);
        Runner.FlowLimits.Apply(flow.Limits, chat);
        Runner.FlowLimits.Apply(flow.Limits, realtime);

        // P15 (c), P19 (i): a rate is a real number on the options too, never rounded to a whole one.
        Assert.Equal(0.5, teams.ManagementWritesPerMinute);
        Assert.Equal(3, teams.ManagementBurst);
        Assert.Equal(1.5, chat.ConversationCreatesPerMinute);
        Assert.Null(chat.ConversationCreateBurst);
        Assert.Equal(0.25, realtime.UserReactionPerSecond);
    }

    [Theory]
    [MemberData(nameof(BadFlows))]
    public void RejectsWhatARunnerCouldOnlyMisread(string label, string overlay, string error)
    {
        using JsonDocument document = JsonDocument.Parse(Compose(overlay));

        FormatException exception = Assert.Throws<FormatException>(() => FlowFixtureParser.ParseV2($"{label}.json", document.RootElement));

        Assert.Contains(error, exception.Message, StringComparison.Ordinal);
    }

    /// <summary>The flows that parse (<see cref="EveryFlowParses"/> names the ones that do not).</summary>
    private static IEnumerable<FlowFixture> Parsed() =>
        FlowFixtureParser.LoadEach(FixturesRoot).Where(l => l.Flow is not null).Select(l => l.Flow!);

    /// <summary>A valid base flow with the overlay's top-level members replacing its own.</summary>
    private static string Compose(string overlay)
    {
        var flow = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        using JsonDocument baseDocument = JsonDocument.Parse("""
            {"format":2,"description":"test",
             "seed":{"users":["alice","bob"],"conversations":[{"name":"c1","type":"group","owner":"alice","members":["alice","bob"],"messages":[{"sender":"alice","count":2}]}]},
             "steps":[{"actor":"alice","dir":"barrier"}]}
            """);
        using JsonDocument overlayDocument = JsonDocument.Parse(overlay);
        foreach (JsonProperty p in baseDocument.RootElement.EnumerateObject())
        {
            flow[p.Name] = p.Value.Clone();
        }

        foreach (JsonProperty p in overlayDocument.RootElement.EnumerateObject())
        {
            flow[p.Name] = p.Value.Clone();
        }

        return JsonSerializer.Serialize(flow);
    }
}
