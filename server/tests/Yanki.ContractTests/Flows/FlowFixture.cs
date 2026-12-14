using System.Text.Json;
using System.Text.RegularExpressions;

namespace Yanki.ContractTests.Flows;

/// <summary>
/// A golden flow in format v2 (<c>docs/protocol.md</c>, "Altın fixture biçimi v2"): several actors
/// (one actor is one connection), a seeded initial state, HTTP steps and server actions. A v1 file of
/// <c>api/fixtures/ws</c> is read through the same parser and comes out as a single-actor flow, so one
/// runner covers both. This type only parses and validates; executing a flow against a host is the
/// runner's job (<c>Runner/FlowRunner</c>).
/// </summary>
internal sealed record FlowFixture(
    string Name,
    string File,
    int Format,
    string Description,
    FlowSeed Seed,
    IReadOnlyDictionary<string, string?> Actors,
    IReadOnlyDictionary<string, double> Limits,
    string? ClientActor,
    IReadOnlyList<FlowStep> Steps)
{
    /// <summary>The single actor of a normalised v1 flow.</summary>
    public const string V1Actor = "client";

    /// <summary>The feature level of a flow without <c>featureLevel</c> (an M2 flow, and every v1 flow): it runs at every level.</summary>
    public const int DefaultFeatureLevel = 0;

    /// <summary>The feature level an M2 server announces; the highest level an M2 flow may need.</summary>
    public const int M2FeatureLevel = 2;

    /// <summary>The feature level of M3 (P1): what an M3 node announces and an M3 flow needs.</summary>
    public const int M3FeatureLevel = 3;

    /// <summary>The feature level of M4 (docs/m4-plan.md T14): what an M4 flow needs.</summary>
    public const int M4FeatureLevel = 4;

    /// <summary>The feature level of M5 (docs/m5-plan.md T16): what an M5 flow needs.</summary>
    public const int M5FeatureLevel = 5;

    /// <summary>Fixture knobs a runner maps onto its own options (M2, then "M3 ekleri").</summary>
    public static readonly IReadOnlySet<string> LimitKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "userSendBurst",
        "userSendPerSecond",
        "replayLiveBufferCapacity",
        "maxBodyLength",
        "maxFocus",
        "maxPresenceSubscriptions",
        "maxGroupMembers",
        "maxMentionsPerMessage",
        "maxReactionsPerMessage",
        "editWindowSeconds",
        "everyoneMaxMembers",
        "userReactionBurst",
        "userReactionPerSecond",
        "userCreateBurst",
        "userCreatePerMinute",
        "userManageBurst",
        "userManagePerMinute",

        // M5 ("M5 ekleri"): the ring limit, the participant limit, the start bucket, and web push turned on (1).
        "ringMaxMembers",
        "maxCallParticipants",
        "userCallStartBurst",
        "userCallStartPerMinute",
        "webPushEnabled",
    };

    /// <summary>The token-bucket burst knobs: whole numbers of operations.</summary>
    public static bool IsBurstKey(string key) => key.EndsWith("Burst", StringComparison.Ordinal);

    /// <summary>The feature level the flow needs (docs/protocol.md "M3 ekleri", <c>featureLevel</c>); 0 when absent.</summary>
    public int FeatureLevel { get; init; } = DefaultFeatureLevel;

    /// <summary>False for a client-only flow (<c>serverReplay: false</c>): no server runner runs it.</summary>
    public bool ServerReplay { get; init; } = true;
}

internal sealed record FlowSeed(IReadOnlyList<string> Users, IReadOnlyList<FlowSeedConversation> Conversations)
{
    public static FlowSeed Empty { get; } = new([], []);

    /// <summary>Every seed user with its defaults applied, in seed order (<see cref="Users"/> holds their names).</summary>
    public IReadOnlyList<FlowSeedUser> UserDetails { get; init; } = [];

    public IReadOnlyList<FlowSeedTeam> Teams { get; init; } = [];

    /// <summary>The names of the active users: the default actors and the only users an actor may name.</summary>
    public IEnumerable<string> ActiveUsers =>
        UserDetails.Count == 0 ? Users : UserDetails.Where(u => u.Active).Select(u => u.Name);
}

/// <summary>A seed user; defaults <c>displayName = name</c>, <c>upn = name@corp.example</c>, <c>active = true</c>.</summary>
internal sealed record FlowSeedUser(string Name, string DisplayName, string Upn, bool Active)
{
    public const string UpnDomain = "corp.example";

    public bool HasDefaults => DisplayName == Name && Upn == $"{Name}@{UpnDomain}" && Active;
}

internal sealed record FlowSeedTeam(string Name, IReadOnlyList<FlowSeedTeamMember> Members);

internal sealed record FlowSeedTeamMember(string User, string Role);

internal sealed record FlowSeedConversation(
    string Name,
    string Type,
    string? Owner,
    string? Title,
    IReadOnlyList<FlowSeedMember> Members,
    IReadOnlyList<FlowSeedMessages> Messages,
    IReadOnlyList<long> Deleted,
    IReadOnlyDictionary<string, long> LastRead)
{
    public long MessageCount => Messages.Sum(m => (long)m.Count);

    /// <summary>The team of a team channel.</summary>
    public string? Team { get; init; }

    /// <summary>The team's General channel.</summary>
    public bool General { get; init; }

    /// <summary><c>"public"</c> or <c>"private"</c> for a channel that writes it.</summary>
    public string? Visibility { get; init; }

    public string? Topic { get; init; }

    /// <summary>Archived after every other seed step.</summary>
    public bool Archived { get; init; }

    public IReadOnlyList<FlowSeedReaction> Reactions { get; init; } = [];

    public IReadOnlyList<FlowSeedEdit> Edits { get; init; } = [];

    /// <summary>Whether the conversation uses a seed field of "M3 ekleri".</summary>
    public bool UsesM3Fields =>
        Team is not null || General || Visibility is not null || Topic is not null || Archived || Reactions.Count > 0 || Edits.Count > 0
        || Members.Any(m => m.Muted || m.NotifyLevel is not null)
        || Messages.Any(m => m.Parent is not null || m.Mentions.Count > 0 || m.Everyone || m.AgeSeconds is not null);
}

internal sealed record FlowSeedMember(string User, long? VisibleFromSeq, string? Role)
{
    public bool Muted { get; init; }

    /// <summary><c>"all"</c>, <c>"mentions"</c> or <c>"none"</c> when the fixture writes it.</summary>
    public string? NotifyLevel { get; init; }
}

internal sealed record FlowSeedMessages(string Sender, int Count)
{
    /// <summary>The root's seq when every message of the batch is a reply to it.</summary>
    public long? Parent { get; init; }

    /// <summary>User names mentioned by every message of the batch.</summary>
    public IReadOnlyList<string> Mentions { get; init; } = [];

    public bool Everyone { get; init; }

    /// <summary><c>createdAt</c> = seeding time minus this many seconds.</summary>
    public long? AgeSeconds { get; init; }
}

internal sealed record FlowSeedReaction(long Seq, string User, string Emoji);

internal sealed record FlowSeedEdit(long Seq, string Body);

/// <summary>One fixture file: its flow, or why it did not parse.</summary>
internal sealed record FlowLoad(string File, FlowFixture? Flow, FormatException? Error);

/// <summary>One step. <see cref="Raw"/> keeps the JSON for the fields a runner reads.</summary>
internal sealed record FlowStep(string Dir, string? Actor, string? Action, JsonElement Raw)
{
    /// <summary>The <c>json</c> member (c2s and the single-frame s2c form).</summary>
    public JsonElement? Json => Raw.TryGetProperty("json", out JsonElement json) ? json : null;

    /// <summary>The close code an <c>s2c</c> close step expects, or a v1 top-level close.</summary>
    public int? CloseCode =>
        Raw.TryGetProperty("close", out JsonElement close) && close.TryGetProperty("code", out JsonElement code)
            ? code.GetInt32()
            : null;

    /// <summary>A <c>c2s</c> the client runner waits for instead of triggering (<c>queued: true</c>); an ordinary c2s for a server runner.</summary>
    public bool Queued => Raw.TryGetProperty("queued", out JsonElement queued) && queued.ValueKind == JsonValueKind.True;

    /// <summary>A step only the client runner plays (<c>client-action</c>, <c>client-expect</c>).</summary>
    public bool ClientOnly => Dir is "client-action" or "client-expect";
}

/// <summary>Parses and validates flow fixtures; the rules mirror <c>@yanki/test-utils</c> <c>flow.ts</c>.</summary>
internal static partial class FlowFixtureParser
{
    private static readonly HashSet<string> Directions = new(StringComparer.Ordinal)
    {
        "c2s", "s2c", "http", "barrier", "drop", "server-action", "client-action", "client-expect",
    };

    private static readonly HashSet<string> ServerActions = new(StringComparer.Ordinal)
    {
        "drain", "revoke-session", "pause-replay", "pause-replay-after-bound", "resume-replay",
        "unavailable-next", "lose-next-live", "index-sync", "scan-settle", "file-policy",

        // M5 ("M5 ekleri").
        "ring-expire", "media-event",
    };

    /// <summary>The events of <c>media-event</c> (docs/protocol.md "M5 ekleri").</summary>
    internal static readonly IReadOnlySet<string> MediaEvents = new HashSet<string>(StringComparer.Ordinal)
    {
        "participant-joined", "participant-left", "room-finished",
    };

    /// <summary>The verdicts of <c>scan-settle</c> (docs/protocol.md "M4 ekleri").</summary>
    internal static readonly IReadOnlySet<string> ScanVerdicts = new HashSet<string>(StringComparer.Ordinal)
    {
        "clean", "harmful", "failed", "not-scanned",
    };

    private static readonly HashSet<string> ActorActions = new(StringComparer.Ordinal)
    {
        "revoke-session", "pause-replay", "pause-replay-after-bound", "resume-replay", "unavailable-next", "lose-next-live",
    };

    private static readonly HashSet<string> ProducerKinds = new(StringComparer.Ordinal) { "user", "conv", "msg", "token", "ref", "team", "audit" };

    private static readonly HashSet<string> MatcherKinds = new(StringComparer.Ordinal) { "bind", "absent", "unordered" };

    /// <summary>The key of an expected object that forbids keys it does not write ("M3 ekleri", "Yer tutucular").</summary>
    public const string ExactKey = "{{exact}}";

    [GeneratedRegex(@"\{\{([^{}]*)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    /// <summary>Every flow: the v1 files of <c>ws/</c> (normalised) and the v2 files of <c>chat/</c>, each sorted by name.</summary>
    public static IReadOnlyList<FlowFixture> LoadAll(string fixturesRoot)
    {
        var flows = new List<FlowFixture>();
        foreach (FlowLoad load in LoadEach(fixturesRoot))
        {
            flows.Add(load.Flow ?? throw load.Error!);
        }

        return flows;
    }

    /// <summary>
    /// Every fixture file, parsed one by one: a file that does not parse carries its error instead of hiding the
    /// others. <see cref="LoadAll"/> throws the first error; the parser test reports them all.
    /// </summary>
    public static IReadOnlyList<FlowLoad> LoadEach(string fixturesRoot)
    {
        var loads = new List<FlowLoad>();
        foreach (string file in Files(Path.Combine(fixturesRoot, "ws")))
        {
            loads.Add(Load(file, FromV1));
        }

        foreach (string file in Files(Path.Combine(fixturesRoot, "chat")))
        {
            loads.Add(Load(file, ParseV2));
        }

        return loads;

        static FlowLoad Load(string file, Func<string, FlowFixture> parse)
        {
            try
            {
                return new FlowLoad(file, parse(file), null);
            }
            catch (FormatException ex)
            {
                return new FlowLoad(file, null, ex);
            }
        }
    }

    /// <summary>One flow by name (the file name without extension), parsed on its own.</summary>
    public static FlowFixture Load(string fixturesRoot, string name)
    {
        string v2 = Path.Combine(fixturesRoot, "chat", name + ".json");
        return System.IO.File.Exists(v2) ? ParseV2(v2) : FromV1(Path.Combine(fixturesRoot, "ws", name + ".json"));
    }

    private static JsonDocument ParseJson(string file)
    {
        try
        {
            return JsonDocument.Parse(System.IO.File.ReadAllBytes(file));
        }
        catch (JsonException ex)
        {
            throw new FormatException($"{Path.GetFileName(file)}: not valid JSON: {ex.Message}", ex);
        }
    }

    private static IEnumerable<string> Files(string directory) =>
        Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal)
            : [];

    /// <summary>Express a v1 fixture as a single-actor v2 flow (docs/protocol.md, "v1'in v2 karşılığı").</summary>
    public static FlowFixture FromV1(string file)
    {
        using JsonDocument document = ParseJson(file);
        JsonElement root = document.RootElement.Clone();
        string where = Path.GetFileName(file);
        Require(root.ValueKind == JsonValueKind.Object, where, "fixture root must be an object");
        Require(!root.TryGetProperty("format", out _), where, "a v1 fixture has no \"format\"");
        Require(root.TryGetProperty("frames", out JsonElement frames) && frames.ValueKind == JsonValueKind.Array, where, "\"frames\" must be an array");

        var steps = new List<FlowStep>();
        int index = 0;
        foreach (JsonElement frame in frames.EnumerateArray())
        {
            string at = $"{where}: frames[{index++}]";
            string dir = RequireString(frame, "dir", at);
            switch (dir)
            {
                case "server-action":
                    string action = RequireString(frame, "action", at);
                    Require(ServerActions.Contains(action), at, $"unknown server action \"{action}\"");
                    steps.Add(new FlowStep(dir, ActorActions.Contains(action) ? FlowFixture.V1Actor : null, action, frame));
                    break;
                case "c2s" or "s2c":
                    Require(frame.TryGetProperty("json", out _) || (dir == "s2c" && frame.TryGetProperty("close", out _)), at, "needs \"json\" or \"close\"");
                    steps.Add(new FlowStep(dir, FlowFixture.V1Actor, null, frame));
                    break;
                default:
                    throw new FormatException($"{at}: \"dir\" must be c2s, s2c or server-action in a v1 fixture");
            }
        }

        if (root.TryGetProperty("close", out JsonElement close))
        {
            using JsonDocument closeStep = JsonDocument.Parse($$"""{"dir":"s2c","actor":"{{FlowFixture.V1Actor}}","close":{{close.GetRawText()}}}""");
            steps.Add(new FlowStep("s2c", FlowFixture.V1Actor, null, closeStep.RootElement.Clone()));
        }

        bool clientReplay = !(root.TryGetProperty("clientReplay", out JsonElement replay) && replay.ValueKind == JsonValueKind.False);
        return new FlowFixture(
            Path.GetFileNameWithoutExtension(file),
            file,
            1,
            root.TryGetProperty("description", out JsonElement d) ? d.GetString() ?? string.Empty : string.Empty,
            FlowSeed.Empty,
            new Dictionary<string, string?>(StringComparer.Ordinal) { [FlowFixture.V1Actor] = null },
            new Dictionary<string, double>(StringComparer.Ordinal),
            clientReplay ? FlowFixture.V1Actor : null,
            steps);
    }

    /// <summary>Parse one v2 file. Throws <see cref="FormatException"/> naming the file and the step.</summary>
    public static FlowFixture ParseV2(string file)
    {
        using JsonDocument document = ParseJson(file);
        return ParseV2(file, document.RootElement.Clone());
    }

    public static FlowFixture ParseV2(string file, JsonElement root)
    {
        string where = Path.GetFileName(file);
        Require(root.ValueKind == JsonValueKind.Object, where, "fixture root must be an object");
        Require(root.TryGetProperty("format", out JsonElement format) && format.ValueKind == JsonValueKind.Number && format.GetInt32() == 2, where, "\"format\" must be 2");
        string description = RequireString(root, "description", where);
        FlowSeed seed = root.TryGetProperty("seed", out JsonElement seedElement) ? ParseSeed(seedElement, where) : FlowSeed.Empty;
        Dictionary<string, string?> actors = ParseActors(root, seed, where);
        Require(actors.Count > 0, where, "a flow needs at least one actor");
        Dictionary<string, double> limits = ParseLimits(root, where);

        Require(root.TryGetProperty("steps", out JsonElement stepsElement) && stepsElement.ValueKind == JsonValueKind.Array && stepsElement.GetArrayLength() > 0, where, "\"steps\" must be a non-empty array");
        var steps = new List<FlowStep>();
        int index = 0;
        foreach (JsonElement raw in stepsElement.EnumerateArray())
        {
            steps.Add(ParseStep(raw, $"{where}: steps[{index++}]", actors));
        }

        string? clientActor = root.TryGetProperty("clientActor", out JsonElement ca) ? ca.GetString() : null;
        Require(clientActor is null || actors.ContainsKey(clientActor), where, $"clientActor \"{clientActor}\" is not an actor");

        // A client-only step of another actor is a step no runner plays.
        for (int i = 0; i < steps.Count; i++)
        {
            Require(!steps[i].ClientOnly || steps[i].Actor == clientActor, $"{where}: steps[{i}]", $"a {steps[i].Dir} step must be the clientActor's");
        }

        int featureLevel = FlowFixture.DefaultFeatureLevel;
        if (root.TryGetProperty("featureLevel", out JsonElement level))
        {
            Require(level.ValueKind == JsonValueKind.Number && level.TryGetInt32(out featureLevel) && featureLevel >= 0, where, "\"featureLevel\" must be a non-negative integer");
        }

        bool serverReplay = true;
        if (root.TryGetProperty("serverReplay", out JsonElement replay))
        {
            Require(replay.ValueKind is JsonValueKind.True or JsonValueKind.False, where, "\"serverReplay\" must be a boolean");
            serverReplay = replay.ValueKind == JsonValueKind.True;
        }

        var fixture = new FlowFixture(Path.GetFileNameWithoutExtension(file), file, 2, description, seed, actors, limits, clientActor, steps)
        {
            FeatureLevel = featureLevel,
            ServerReplay = serverReplay,
        };
        ValidateReferences(fixture, where);
        return fixture;
    }

    private static FlowSeed ParseSeed(JsonElement seed, string where)
    {
        Require(seed.ValueKind == JsonValueKind.Object, where, "\"seed\" must be an object");
        var users = new List<string>();
        var details = new List<FlowSeedUser>();
        if (seed.TryGetProperty("users", out JsonElement usersElement))
        {
            foreach (JsonElement user in usersElement.EnumerateArray())
            {
                FlowSeedUser detail = ParseUser(user, where);
                Require(!users.Contains(detail.Name), where, $"bad or duplicate seed user \"{detail.Name}\"");
                users.Add(detail.Name);
                details.Add(detail);
            }
        }

        List<FlowSeedTeam> teams = seed.TryGetProperty("teams", out JsonElement teamsElement) ? ParseTeams(teamsElement, users, where) : [];

        var conversations = new List<FlowSeedConversation>();
        if (seed.TryGetProperty("conversations", out JsonElement conversationsElement))
        {
            int index = 0;
            foreach (JsonElement c in conversationsElement.EnumerateArray())
            {
                string at = $"{where}: seed.conversations[{index++}]";
                string name = RequireString(c, "name", at);
                Require(conversations.TrueForAll(x => x.Name != name), at, $"duplicate conversation name \"{name}\"");
                string type = RequireString(c, "type", at);
                Require(type is "dm" or "group" or "channel", at, "\"type\" must be dm, group or channel");

                var members = new List<FlowSeedMember>();
                foreach (JsonElement m in c.GetProperty("members").EnumerateArray())
                {
                    FlowSeedMember member = m.ValueKind == JsonValueKind.String
                        ? new FlowSeedMember(m.GetString()!, null, null)
                        : new FlowSeedMember(
                            RequireString(m, "user", at),
                            m.TryGetProperty("visibleFromSeq", out JsonElement v) ? v.GetInt64() : null,
                            m.TryGetProperty("role", out JsonElement r) ? r.GetString() : null)
                        {
                            Muted = OptionalTrue(m, "muted", at),
                            NotifyLevel = OptionalString(m, "notifyLevel", at),
                        };
                    Require(users.Contains(member.User), at, $"unknown user \"{member.User}\"");
                    Require(members.TrueForAll(x => x.User != member.User), at, "duplicate member");
                    Require(member.VisibleFromSeq is null or >= 1, at, "visibleFromSeq must be >= 1");
                    Require(member.Role is null or "member" or "admin" or "owner", at, "bad role");
                    Require(member.NotifyLevel is null or "all" or "mentions" or "none", at, "\"notifyLevel\" must be all, mentions or none");
                    members.Add(member);
                }

                string? owner = c.TryGetProperty("owner", out JsonElement o) ? o.GetString() : null;
                if (type == "dm")
                {
                    Require(members.Count == 2, at, "a dm has exactly two members");
                    Require(owner is null, at, "a dm has no owner");
                }
                else
                {
                    Require(type != "group" || owner is not null, at, "a group needs an \"owner\"");
                    Require(owner is null || members.Exists(m => m.User == owner), at, $"owner \"{owner}\" is not a member");
                }

                var messages = new List<FlowSeedMessages>();
                var replies = new HashSet<long>();
                long total = 0;
                if (c.TryGetProperty("messages", out JsonElement ms))
                {
                    foreach (JsonElement m in ms.EnumerateArray())
                    {
                        var batch = new FlowSeedMessages(RequireString(m, "sender", at), m.GetProperty("count").GetInt32())
                        {
                            Parent = m.TryGetProperty("parent", out JsonElement parent) ? parent.GetInt64() : null,
                            Mentions = m.TryGetProperty("mentions", out JsonElement mentions) ? StringList(mentions, "mentions", at) : [],
                            Everyone = OptionalTrue(m, "everyone", at),
                            AgeSeconds = m.TryGetProperty("ageSeconds", out JsonElement age) ? NonNegativeInteger(age, "ageSeconds", at) : null,
                        };
                        Require(members.Exists(x => x.User == batch.Sender), at, $"sender \"{batch.Sender}\" is not a member");
                        Require(batch.Count >= 1, at, "count must be >= 1");
                        Require(batch.Parent is null || (batch.Parent >= 1 && batch.Parent <= total && !replies.Contains(batch.Parent.Value)), at, $"\"parent\" {batch.Parent} is not an earlier seeded root");
                        Require(batch.Mentions.All(users.Contains), at, "\"mentions\" names an unknown user");
                        if (batch.Parent is not null)
                        {
                            for (long seq = total + 1; seq <= total + batch.Count; seq++)
                            {
                                replies.Add(seq);
                            }
                        }

                        total += batch.Count;
                        messages.Add(batch);
                    }
                }

                var reactions = new List<FlowSeedReaction>();
                if (c.TryGetProperty("reactions", out JsonElement rs))
                {
                    foreach (JsonElement r in rs.EnumerateArray())
                    {
                        var reaction = new FlowSeedReaction(r.GetProperty("seq").GetInt64(), RequireString(r, "user", at), RequireString(r, "emoji", at));
                        Require(reaction.Seq >= 1 && reaction.Seq <= total, at, $"reaction on unseeded seq {reaction.Seq}");
                        Require(members.Exists(x => x.User == reaction.User), at, $"reaction by non-member \"{reaction.User}\"");
                        reactions.Add(reaction);
                    }
                }

                var edits = new List<FlowSeedEdit>();
                if (c.TryGetProperty("edits", out JsonElement es))
                {
                    foreach (JsonElement e in es.EnumerateArray())
                    {
                        var edit = new FlowSeedEdit(e.GetProperty("seq").GetInt64(), RequireString(e, "body", at));
                        Require(edit.Seq >= 1 && edit.Seq <= total, at, $"edit of unseeded seq {edit.Seq}");
                        edits.Add(edit);
                    }
                }
                var deleted = new List<long>();
                if (c.TryGetProperty("deleted", out JsonElement ds))
                {
                    foreach (JsonElement s in ds.EnumerateArray())
                    {
                        long seq = s.GetInt64();
                        Require(seq >= 1 && seq <= total && !deleted.Contains(seq), at, $"bad deleted seq {seq}");
                        deleted.Add(seq);
                    }
                }

                var lastRead = new Dictionary<string, long>(StringComparer.Ordinal);
                if (c.TryGetProperty("lastRead", out JsonElement lr))
                {
                    foreach (JsonProperty p in lr.EnumerateObject())
                    {
                        Require(members.Exists(x => x.User == p.Name), at, $"lastRead for non-member \"{p.Name}\"");
                        lastRead[p.Name] = p.Value.GetInt64();
                    }
                }

                Require(members.TrueForAll(m => m.VisibleFromSeq is null || m.VisibleFromSeq <= total + 1), at, "visibleFromSeq is beyond lastSeq + 1");
                string? title = c.TryGetProperty("title", out JsonElement t) ? t.GetString() : null;
                var conversation = new FlowSeedConversation(name, type, owner, title, members, messages, deleted, lastRead)
                {
                    Team = OptionalString(c, "team", at),
                    General = OptionalTrue(c, "general", at),
                    Visibility = OptionalString(c, "visibility", at),
                    Topic = c.TryGetProperty("topic", out JsonElement topic) ? topic.GetString() : null,
                    Archived = OptionalTrue(c, "archived", at),
                    Reactions = reactions,
                    Edits = edits,
                };
                ValidateChannel(conversation, teams, at);
                conversations.Add(conversation);
            }
        }

        foreach (FlowSeedTeam team in teams)
        {
            List<FlowSeedConversation> general = conversations.FindAll(c => c.Team == team.Name && c.General);
            string at = $"{where}: seed.teams \"{team.Name}\"";
            Require(general.Count == 1, at, "a team needs exactly one General channel (\"team\" and \"general\": true)");
            Require(
                general[0].Members.Select(m => m.User).ToHashSet(StringComparer.Ordinal).SetEquals(team.Members.Select(m => m.User)),
                at,
                "the General channel's members must be the team's members");
        }

        return new FlowSeed(users, conversations) { UserDetails = details, Teams = teams };
    }

    private static FlowSeedUser ParseUser(JsonElement user, string where)
    {
        if (user.ValueKind == JsonValueKind.String)
        {
            string plain = user.GetString()!;
            Require(plain.Length > 0, where, "a seed user needs a name");
            return new FlowSeedUser(plain, plain, $"{plain}@{FlowSeedUser.UpnDomain}", Active: true);
        }

        Require(user.ValueKind == JsonValueKind.Object, where, "a seed user is a name or an object");
        string name = RequireString(user, "name", where);
        bool active = true;
        if (user.TryGetProperty("active", out JsonElement a))
        {
            Require(a.ValueKind is JsonValueKind.True or JsonValueKind.False, where, $"user \"{name}\": \"active\" must be a boolean");
            active = a.ValueKind == JsonValueKind.True;
        }

        return new FlowSeedUser(
            name,
            OptionalString(user, "displayName", where) ?? name,
            OptionalString(user, "upn", where) ?? $"{name}@{FlowSeedUser.UpnDomain}",
            active);
    }

    private static List<FlowSeedTeam> ParseTeams(JsonElement element, List<string> users, string where)
    {
        var teams = new List<FlowSeedTeam>();
        int index = 0;
        foreach (JsonElement t in element.EnumerateArray())
        {
            string at = $"{where}: seed.teams[{index++}]";
            string name = RequireString(t, "name", at);
            Require(teams.TrueForAll(x => x.Name != name), at, $"duplicate team name \"{name}\"");
            Require(t.TryGetProperty("members", out JsonElement membersElement) && membersElement.ValueKind == JsonValueKind.Array, at, "\"members\" must be an array");
            var members = new List<FlowSeedTeamMember>();
            foreach (JsonElement m in membersElement.EnumerateArray())
            {
                FlowSeedTeamMember member = m.ValueKind == JsonValueKind.String
                    ? new FlowSeedTeamMember(m.GetString()!, "member")
                    : new FlowSeedTeamMember(RequireString(m, "user", at), OptionalString(m, "role", at) ?? "member");
                Require(users.Contains(member.User), at, $"unknown user \"{member.User}\"");
                Require(members.TrueForAll(x => x.User != member.User), at, "duplicate team member");
                Require(member.Role is "member" or "owner", at, "a team role must be member or owner");
                members.Add(member);
            }

            Require(members.Exists(m => m.Role == "owner"), at, "a team needs at least one owner");
            teams.Add(new FlowSeedTeam(name, members));
        }

        return teams;
    }

    private static void ValidateChannel(FlowSeedConversation c, List<FlowSeedTeam> teams, string at)
    {
        Require(c.Type == "channel" || (c.Team is null && !c.General && c.Visibility is null), at, "\"team\", \"general\" and \"visibility\" belong to a channel");
        Require(c.Visibility is null or "public" or "private", at, "\"visibility\" must be public or private");
        if (c.General)
        {
            Require(c.Team is not null, at, "a General channel needs its \"team\"");
            Require(c.Title is null, at, "a General channel carries no \"title\"");
            Require(c.Visibility is null or "public", at, "a General channel is public");
        }

        if (c.Team is not null)
        {
            FlowSeedTeam? team = teams.Find(t => t.Name == c.Team);
            Require(team is not null, at, $"unknown team \"{c.Team}\"");
            Require(c.Members.All(m => team.Members.Any(x => x.User == m.User)), at, $"a channel member is not a member of team \"{c.Team}\"");
        }
    }

    private static Dictionary<string, string?> ParseActors(JsonElement root, FlowSeed seed, string where)
    {
        var actors = new Dictionary<string, string?>(StringComparer.Ordinal);
        var active = seed.ActiveUsers.ToHashSet(StringComparer.Ordinal);
        if (!root.TryGetProperty("actors", out JsonElement element))
        {
            foreach (string user in seed.Users.Where(active.Contains))
            {
                actors[user] = user;
            }

            return actors;
        }

        foreach (JsonProperty actor in element.EnumerateObject())
        {
            string user = RequireString(actor.Value, "user", where);
            Require(seed.Users.Contains(user), where, $"actor \"{actor.Name}\" names unknown user \"{user}\"");
            Require(active.Contains(user), where, $"actor \"{actor.Name}\" names inactive user \"{user}\"");
            actors[actor.Name] = user;
        }

        return actors;
    }

    private static bool OptionalTrue(JsonElement element, string property, string where)
    {
        if (!element.TryGetProperty(property, out JsonElement value))
        {
            return false;
        }

        Require(value.ValueKind == JsonValueKind.True, where, $"\"{property}\" is written only as true");
        return true;
    }

    private static string? OptionalString(JsonElement element, string property, string where)
    {
        if (!element.TryGetProperty(property, out JsonElement value))
        {
            return null;
        }

        Require(value.ValueKind == JsonValueKind.String && value.GetString()!.Length > 0, where, $"\"{property}\" must be a non-empty string");
        return value.GetString();
    }

    private static long NonNegativeInteger(JsonElement value, string property, string where)
    {
        long number = -1;
        Require(value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out number) && number >= 0, where, $"\"{property}\" must be a non-negative integer");
        return number;
    }

    private static List<string> StringList(JsonElement element, string property, string where)
    {
        Require(element.ValueKind == JsonValueKind.Array, where, $"\"{property}\" must be an array");
        var list = new List<string>();
        foreach (JsonElement item in element.EnumerateArray())
        {
            Require(item.ValueKind == JsonValueKind.String && item.GetString()!.Length > 0, where, $"\"{property}\" items must be non-empty strings");
            list.Add(item.GetString()!);
        }

        return list;
    }

    private static Dictionary<string, double> ParseLimits(JsonElement root, string where)
    {
        var limits = new Dictionary<string, double>(StringComparer.Ordinal);
        if (!root.TryGetProperty("limits", out JsonElement element))
        {
            return limits;
        }

        foreach (JsonProperty limit in element.EnumerateObject())
        {
            Require(FlowFixture.LimitKeys.Contains(limit.Name), where, $"unknown limit \"{limit.Name}\"");
            Require(limit.Value.ValueKind == JsonValueKind.Number && limit.Value.GetDouble() > 0, where, $"limit \"{limit.Name}\" must be a positive number");
            Require(!FlowFixture.IsBurstKey(limit.Name) || limit.Value.TryGetInt64(out _), where, $"limit \"{limit.Name}\" must be a positive integer");
            Require(limit.Name != "webPushEnabled" || limit.Value.GetDouble() == 1, where, "limit \"webPushEnabled\" is written only as 1");
            limits[limit.Name] = limit.Value.GetDouble();
        }

        return limits;
    }

    private static FlowStep ParseStep(JsonElement raw, string where, Dictionary<string, string?> actors)
    {
        Require(raw.ValueKind == JsonValueKind.Object, where, "must be an object");
        string dir = RequireString(raw, "dir", where);
        Require(Directions.Contains(dir), where, "\"dir\" must be c2s, s2c, http, barrier, drop, server-action, client-action or client-expect");
        string? actor = raw.TryGetProperty("actor", out JsonElement a) ? a.GetString() : null;
        Require(actor is null || actors.ContainsKey(actor), where, $"unknown actor \"{actor}\"");
        Require(dir == "server-action" || actor is not null, where, "\"actor\" is required");
        Require(dir == "c2s" || !raw.TryGetProperty("queued", out _), where, "only a c2s step can be \"queued\"");

        switch (dir)
        {
            case "c2s":
                Require(raw.TryGetProperty("json", out JsonElement json) && json.ValueKind == JsonValueKind.Object, where, "\"json\" must be an object");
                Require(!raw.TryGetProperty("queued", out JsonElement queued) || queued.ValueKind == JsonValueKind.True, where, "\"queued\" is written only as true");
                return new FlowStep(dir, actor, null, raw);

            case "client-action":
                Require(raw.TryGetProperty("json", out JsonElement frameBody) && frameBody.ValueKind == JsonValueKind.Object && frameBody.EnumerateObject().Count() == 1, where, "\"json\" must be a ClientFrame body: an object with one member");
                return new FlowStep(dir, actor, null, raw);

            case "client-expect":
                bool quiet = raw.TryGetProperty("quiet", out JsonElement q);
                bool hasView = raw.TryGetProperty("view", out JsonElement view);
                Require(quiet != hasView, where, "a client-expect step needs exactly one of \"quiet\", \"view\"");
                if (quiet)
                {
                    Require(q.ValueKind == JsonValueKind.True, where, "\"quiet\" is written only as true");
                }
                else
                {
                    Require(view.ValueKind == JsonValueKind.Object, where, "\"view\" must be an object");
                    RequireString(view, "conversation", where);
                    Require(!(view.TryGetProperty("seq", out JsonElement seq) && view.TryGetProperty("clientMsgId", out _)), where, "a view names \"seq\" or \"clientMsgId\", not both");
                    Require(seq.ValueKind == JsonValueKind.Undefined || (seq.ValueKind == JsonValueKind.Number && seq.GetInt64() >= 1), where, "view \"seq\" must be a number >= 1");
                    Require(!view.TryGetProperty("clientMsgId", out _) || RequireString(view, "clientMsgId", where).Length > 0, where, "bad view \"clientMsgId\"");
                    Require(view.TryGetProperty("expect", out JsonElement expect) && expect.ValueKind == JsonValueKind.Object, where, "view \"expect\" must be an object");
                }

                return new FlowStep(dir, actor, null, raw);

            case "s2c":
                int forms = new[] { "json", "unordered", "messages", "close" }.Count(f => raw.TryGetProperty(f, out _));
                Require(forms == 1, where, "an s2c step needs exactly one of \"json\", \"unordered\", \"messages\", \"close\"");
                if (raw.TryGetProperty("unordered", out JsonElement unordered))
                {
                    Require(unordered.ValueKind == JsonValueKind.Array && unordered.GetArrayLength() >= 2, where, "\"unordered\" must be an array of at least two frames");
                }

                if (raw.TryGetProperty("messages", out JsonElement messages))
                {
                    long from = messages.GetProperty("fromSeq").GetInt64();
                    long to = messages.GetProperty("toSeq").GetInt64();
                    Require(from >= 1 && to >= from, where, "bad messages range");
                    string evt = messages.TryGetProperty("event", out JsonElement e) ? e.GetString() ?? string.Empty : "messageAppended";
                    Require(evt is "messageAppended" or "messageChanged", where, "bad messages event");
                }

                return new FlowStep(dir, actor, null, raw);

            case "http":
                JsonElement request = raw.GetProperty("request");
                JsonElement response = raw.GetProperty("response");
                string method = RequireString(request, "method", where);
                Require(method is "GET" or "POST" or "PUT" or "PATCH" or "DELETE", where, $"unsupported method \"{method}\"");
                Require(RequireString(request, "path", where).StartsWith('/'), where, "\"request.path\" must start with \"/\"");
                Require(response.TryGetProperty("status", out JsonElement status) && status.GetInt32() >= 100, where, "\"response.status\" is required");
                if (response.TryGetProperty("headers", out JsonElement headers))
                {
                    RequireHeaders(headers, where, "response.headers");
                }

                // M4 ("M4 ekleri"): request headers, a text body instead of json, and a text response.
                if (request.TryGetProperty("headers", out JsonElement requestHeaders))
                {
                    RequireHeaders(requestHeaders, where, "request.headers");
                }

                if (request.TryGetProperty("body", out JsonElement requestBody))
                {
                    Require(!request.TryGetProperty("json", out _), where, "\"request\" takes \"json\" or \"body\", not both");
                    Require(
                        requestBody.ValueKind == JsonValueKind.Object
                            && requestBody.TryGetProperty("text", out JsonElement text)
                            && text.ValueKind == JsonValueKind.String
                            && requestBody.EnumerateObject().Count() == 1,
                        where,
                        "\"request.body\" must be {\"text\": \"…\"}");
                }

                if (response.TryGetProperty("text", out JsonElement responseText))
                {
                    Require(responseText.ValueKind == JsonValueKind.String, where, "\"response.text\" must be a string");
                    Require(!response.TryGetProperty("json", out _), where, "\"response\" takes \"json\" or \"text\", not both");
                }

                return new FlowStep(dir, actor, null, raw);

            case "server-action":
                string action = RequireString(raw, "action", where);
                Require(ServerActions.Contains(action), where, $"unknown server action \"{action}\"");
                Require(!ActorActions.Contains(action) || actor is not null, where, $"server action \"{action}\" needs an \"actor\"");
                if (raw.TryGetProperty("verdict", out JsonElement verdict))
                {
                    Require(action == "scan-settle", where, "\"verdict\" belongs to scan-settle");
                    Require(verdict.ValueKind == JsonValueKind.String && ScanVerdicts.Contains(verdict.GetString()!), where, "\"verdict\" must be clean, harmful, failed or not-scanned");
                }

                // M4 ("M4 ekleri"): file-policy sets the policy's unscanned-downloads value, and nothing else carries it.
                bool hasPolicyValue = raw.TryGetProperty("unscannedDownloadAllowed", out JsonElement allowed);
                Require(action == "file-policy" || !hasPolicyValue, where, "\"unscannedDownloadAllowed\" belongs to file-policy");
                Require(
                    action != "file-policy" || (hasPolicyValue && allowed.ValueKind is JsonValueKind.True or JsonValueKind.False),
                    where,
                    "file-policy needs \"unscannedDownloadAllowed\": true or false");

                // M5 ("M5 ekleri"): ring-expire takes an optional call, media-event an event, a call and (for a participant's
                // event) a user; nothing else carries them.
                bool hasCall = raw.TryGetProperty("call", out JsonElement call);
                bool hasEvent = raw.TryGetProperty("event", out JsonElement mediaEvent);
                bool hasUser = raw.TryGetProperty("user", out JsonElement mediaUser);
                Require(!hasCall || action is "ring-expire" or "media-event", where, "\"call\" belongs to ring-expire and media-event");
                Require(!hasCall || (call.ValueKind == JsonValueKind.String && call.GetString()!.Length > 0), where, "\"call\" must be a string (a {{ref:…}})");
                Require(!hasEvent || action == "media-event", where, "\"event\" belongs to media-event");
                Require(!hasUser || action == "media-event", where, "\"user\" belongs to media-event");
                if (action == "media-event")
                {
                    Require(hasEvent && mediaEvent.ValueKind == JsonValueKind.String && MediaEvents.Contains(mediaEvent.GetString()!), where, "media-event needs \"event\": participant-joined, participant-left or room-finished");
                    Require(hasCall, where, "media-event needs \"call\"");
                    bool participantEvent = mediaEvent.GetString() != "room-finished";
                    Require(hasUser == participantEvent, where, participantEvent ? "a participant's media-event needs \"user\"" : "room-finished takes no \"user\"");
                    Require(!hasUser || mediaUser.ValueKind == JsonValueKind.String, where, "\"user\" must be a seed user's name");
                }

                return new FlowStep(dir, actor, action, raw);

            default:
                return new FlowStep(dir, actor, null, raw);
        }
    }

    private sealed class ReferenceContext(FlowFixture fixture)
    {
        public HashSet<string> Users { get; } = [.. fixture.Seed.Users];

        public HashSet<string> Actors { get; } = [.. fixture.Actors.Keys];

        public Dictionary<string, long> Conversations { get; } =
            fixture.Seed.Conversations.ToDictionary(c => c.Name, c => c.MessageCount, StringComparer.Ordinal);

        public HashSet<string> Teams { get; } = [.. fixture.Seed.Teams.Select(t => t.Name)];

        public Dictionary<string, FlowSeedConversation> Seeded { get; } =
            fixture.Seed.Conversations.ToDictionary(c => c.Name, StringComparer.Ordinal);

        public HashSet<string> Bound { get; } = new(StringComparer.Ordinal);
    }

    private static void ValidateReferences(FlowFixture fixture, string file)
    {
        var context = new ReferenceContext(fixture);
        int index = 0;
        foreach (FlowStep step in fixture.Steps)
        {
            string where = $"{file}: steps[{index++}]";
            JsonElement raw = step.Raw;
            switch (step.Dir)
            {
                case "c2s":
                    CheckTokens(raw.GetProperty("json"), where, context, expectation: false);
                    break;
                case "s2c":
                    if (raw.TryGetProperty("json", out JsonElement json))
                    {
                        CheckTokens(json, where, context, expectation: true);
                    }

                    if (raw.TryGetProperty("unordered", out JsonElement unordered))
                    {
                        CheckTokens(unordered, where, context, expectation: true);
                    }

                    if (raw.TryGetProperty("messages", out JsonElement messages))
                    {
                        string conversation = RequireString(messages, "conversation", where);
                        Require(context.Conversations.TryGetValue(conversation, out long count), where, $"unknown conversation \"{conversation}\"");
                        Require(messages.GetProperty("toSeq").GetInt64() <= count, where, "\"messages\" goes beyond the seeded messages");
                    }

                    break;
                case "http":
                    JsonElement request = raw.GetProperty("request");
                    CheckTokens(request.GetProperty("path"), where, context, expectation: false);
                    if (request.TryGetProperty("json", out JsonElement body))
                    {
                        CheckTokens(body, where, context, expectation: false);
                    }

                    JsonElement response = raw.GetProperty("response");
                    if (response.TryGetProperty("json", out JsonElement responseJson))
                    {
                        CheckTokens(responseJson, where, context, expectation: true);
                    }

                    if (response.TryGetProperty("headers", out JsonElement headers))
                    {
                        CheckTokens(headers, where, context, expectation: true);
                    }

                    break;
                case "client-action":
                    CheckTokens(raw.GetProperty("json"), where, context, expectation: false);
                    break;
                case "server-action":
                    // M5 ("M5 ekleri"): a call named by a value bound earlier, a user by its seed name.
                    if (raw.TryGetProperty("call", out JsonElement call))
                    {
                        CheckTokens(call, where, context, expectation: false);
                    }

                    if (raw.TryGetProperty("user", out JsonElement user))
                    {
                        Require(context.Users.Contains(user.GetString()!), where, $"unknown user \"{user.GetString()}\"");
                    }

                    break;
                case "client-expect":
                    if (raw.TryGetProperty("view", out JsonElement view))
                    {
                        string conversation = view.GetProperty("conversation").GetString()!;
                        Require(context.Conversations.ContainsKey(conversation), where, $"unknown conversation \"{conversation}\"");
                        CheckTokens(view.GetProperty("expect"), where, context, expectation: true);
                    }

                    break;
            }
        }
    }

    private static void CheckTokens(JsonElement value, string where, ReferenceContext context, bool expectation)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                CheckString(value.GetString() ?? string.Empty, where, context, expectation);
                break;
            case JsonValueKind.Array:
                int i = 0;
                foreach (JsonElement item in value.EnumerateArray())
                {
                    Require(i == 0 || !(item.ValueKind == JsonValueKind.String && item.ValueEquals("{{unordered}}")), where, "\"{{unordered}}\" must be the first array item");
                    CheckTokens(item, where, context, expectation);
                    i++;
                }

                break;
            case JsonValueKind.Object:
                foreach (JsonProperty property in value.EnumerateObject())
                {
                    if (property.Name == ExactKey)
                    {
                        Require(expectation, where, $"\"{ExactKey}\" may only appear in an expectation");
                        Require(property.Value.ValueKind == JsonValueKind.True, where, $"\"{ExactKey}\" is written only as true");
                        continue;
                    }

                    CheckString(property.Name, where, context, expectation: false);
                    CheckTokens(property.Value, where, context, expectation);
                }

                break;
        }
    }

    private static void CheckString(string value, string where, ReferenceContext context, bool expectation)
    {
        foreach (Match match in TokenPattern().Matches(value))
        {
            string[] parts = match.Groups[1].Value.Split(':');
            string kind = parts[0];
            string argument = string.Join(':', parts.Skip(1));
            if (MatcherKinds.Contains(kind))
            {
                Require(expectation, where, $"\"{match.Value}\" may only appear in an expectation");
                Require(match.Value == value, where, $"\"{match.Value}\" must be the whole string");
                if (kind == "bind")
                {
                    Require(argument.Length > 0, where, "\"{{bind:…}}\" needs a name");
                    context.Bound.Add(argument);
                }

                continue;
            }

            Require(ProducerKinds.Contains(kind), where, $"unknown placeholder \"{match.Value}\"");
            string first = parts.Length > 1 ? parts[1] : string.Empty;
            switch (kind)
            {
                case "user":
                    Require(context.Users.Contains(first), where, $"\"{match.Value}\" names an unknown user");
                    break;
                case "token":
                    Require(context.Actors.Contains(first), where, $"\"{match.Value}\" names an unknown actor");
                    break;
                case "team":
                    Require(context.Teams.Contains(first), where, $"\"{match.Value}\" names an unknown team");
                    break;
                case "conv":
                    Require(context.Conversations.ContainsKey(first), where, $"\"{match.Value}\" names an unknown conversation");
                    break;
                case "msg":
                    bool seeded = context.Conversations.TryGetValue(first, out long count)
                        && parts.Length == 3
                        && TryParseSeq(parts[2], out long seq)
                        && seq >= 1 && seq <= count;
                    Require(seeded, where, $"\"{match.Value}\" is not a seeded message");
                    break;
                case "ref":
                    Require(context.Bound.Contains(argument), where, $"\"{match.Value}\" is used before its bind");
                    break;
                case "audit":
                    // A producer, but it stands for a value the server computes: written only where a frame is expected.
                    Require(expectation, where, $"\"{match.Value}\" may only appear in an expectation");
                    Require(parts.Length == 5, where, $"\"{match.Value}\" must be {{{{audit:<conv>:<user>:<fromSeq>:<toSeq>}}}}");
                    Require(context.Seeded.TryGetValue(first, out FlowSeedConversation? audited), where, $"\"{match.Value}\" names an unknown conversation");
                    Require(audited.Members.Any(m => m.User == parts[2]), where, $"\"{match.Value}\" names a user who is not a member of \"{first}\"");
                    bool range = TryParseSeq(parts[3], out long fromSeq) && TryParseSeq(parts[4], out long toSeq) && fromSeq >= 1 && fromSeq <= toSeq;
                    Require(range, where, $"\"{match.Value}\" needs integers 1 <= fromSeq <= toSeq");
                    break;
            }
        }
    }

    private static bool TryParseSeq(string text, out long seq) =>
        long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out seq);

    /// <summary>An object of lower-case header names with string values.</summary>
    private static void RequireHeaders(JsonElement headers, string where, string name)
    {
        Require(headers.ValueKind == JsonValueKind.Object, where, $"\"{name}\" must be an object");
        foreach (JsonProperty header in headers.EnumerateObject())
        {
            Require(!header.Name.Any(char.IsUpper), where, $"header \"{header.Name}\" must be lower case");
            Require(header.Value.ValueKind == JsonValueKind.String, where, $"header \"{header.Name}\" must be a string");
        }
    }

    private static string RequireString(JsonElement element, string property, string where)
    {
        Require(element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String && value.GetString()!.Length > 0, where, $"\"{property}\" must be a non-empty string");
        return element.GetProperty(property).GetString()!;
    }

    private static void Require([DoesNotReturnIf(false)] bool condition, string where, string message)
    {
        if (!condition)
        {
            throw new FormatException($"{where}: {message}");
        }
    }
}
