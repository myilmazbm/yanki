using System.Text.Json;
using System.Text.RegularExpressions;

namespace Yanki.ContractTests.Flows;

/// <summary>
/// A golden flow in format v2 (<c>docs/protocol.md</c>, "Altın fixture biçimi v2"): several actors
/// (one actor is one connection), a seeded initial state, HTTP steps and server actions. A v1 file of
/// <c>api/fixtures/ws</c> is read through the same parser and comes out as a single-actor flow, so one
/// runner covers both. This type only parses and validates; executing a flow against a host is the
/// runner's job (m2-hub-inbound, m2-integration).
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

    /// <summary>Fixture knobs a runner maps onto its own options.</summary>
    public static readonly IReadOnlySet<string> LimitKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "userSendBurst",
        "userSendPerSecond",
        "replayLiveBufferCapacity",
        "maxBodyLength",
        "maxFocus",
        "maxPresenceSubscriptions",
        "maxGroupMembers",
    };
}

internal sealed record FlowSeed(IReadOnlyList<string> Users, IReadOnlyList<FlowSeedConversation> Conversations)
{
    public static FlowSeed Empty { get; } = new([], []);
}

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
}

internal sealed record FlowSeedMember(string User, long? VisibleFromSeq, string? Role);

internal sealed record FlowSeedMessages(string Sender, int Count);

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
}

/// <summary>Parses and validates flow fixtures; the rules mirror <c>@yanki/test-utils</c> <c>flow.ts</c>.</summary>
internal static partial class FlowFixtureParser
{
    private static readonly HashSet<string> Directions = new(StringComparer.Ordinal)
    {
        "c2s", "s2c", "http", "barrier", "drop", "server-action",
    };

    private static readonly HashSet<string> ServerActions = new(StringComparer.Ordinal)
    {
        "drain", "revoke-session", "pause-replay", "pause-replay-after-bound", "resume-replay",
    };

    private static readonly HashSet<string> ActorActions = new(StringComparer.Ordinal)
    {
        "revoke-session", "pause-replay", "pause-replay-after-bound", "resume-replay",
    };

    private static readonly HashSet<string> ProducerKinds = new(StringComparer.Ordinal) { "user", "conv", "msg", "token", "ref" };

    private static readonly HashSet<string> MatcherKinds = new(StringComparer.Ordinal) { "bind", "absent", "unordered" };

    [GeneratedRegex(@"\{\{([^{}]*)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    /// <summary>Every flow: the v1 files of <c>ws/</c> (normalised) and the v2 files of <c>chat/</c>, each sorted by name.</summary>
    public static IReadOnlyList<FlowFixture> LoadAll(string fixturesRoot)
    {
        var flows = new List<FlowFixture>();
        foreach (string file in Files(Path.Combine(fixturesRoot, "ws")))
        {
            flows.Add(FromV1(file));
        }

        foreach (string file in Files(Path.Combine(fixturesRoot, "chat")))
        {
            flows.Add(ParseV2(file));
        }

        return flows;
    }

    private static IEnumerable<string> Files(string directory) =>
        Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal)
            : [];

    /// <summary>Express a v1 fixture as a single-actor v2 flow (docs/protocol.md, "v1'in v2 karşılığı").</summary>
    public static FlowFixture FromV1(string file)
    {
        using JsonDocument document = JsonDocument.Parse(System.IO.File.ReadAllBytes(file));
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
        using JsonDocument document = JsonDocument.Parse(System.IO.File.ReadAllBytes(file));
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

        var fixture = new FlowFixture(Path.GetFileNameWithoutExtension(file), file, 2, description, seed, actors, limits, clientActor, steps);
        ValidateReferences(fixture, where);
        return fixture;
    }

    private static FlowSeed ParseSeed(JsonElement seed, string where)
    {
        Require(seed.ValueKind == JsonValueKind.Object, where, "\"seed\" must be an object");
        var users = new List<string>();
        if (seed.TryGetProperty("users", out JsonElement usersElement))
        {
            foreach (JsonElement user in usersElement.EnumerateArray())
            {
                string name = user.GetString() ?? string.Empty;
                Require(name.Length > 0 && !users.Contains(name), where, $"bad or duplicate seed user \"{name}\"");
                users.Add(name);
            }
        }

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
                            m.TryGetProperty("role", out JsonElement r) ? r.GetString() : null);
                    Require(users.Contains(member.User), at, $"unknown user \"{member.User}\"");
                    Require(members.TrueForAll(x => x.User != member.User), at, "duplicate member");
                    Require(member.VisibleFromSeq is null or >= 1, at, "visibleFromSeq must be >= 1");
                    Require(member.Role is null or "member" or "admin" or "owner", at, "bad role");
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
                if (c.TryGetProperty("messages", out JsonElement ms))
                {
                    foreach (JsonElement m in ms.EnumerateArray())
                    {
                        var batch = new FlowSeedMessages(RequireString(m, "sender", at), m.GetProperty("count").GetInt32());
                        Require(members.Exists(x => x.User == batch.Sender), at, $"sender \"{batch.Sender}\" is not a member");
                        Require(batch.Count >= 1, at, "count must be >= 1");
                        messages.Add(batch);
                    }
                }

                long total = messages.Sum(m => (long)m.Count);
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
                conversations.Add(new FlowSeedConversation(name, type, owner, title, members, messages, deleted, lastRead));
            }
        }

        return new FlowSeed(users, conversations);
    }

    private static Dictionary<string, string?> ParseActors(JsonElement root, FlowSeed seed, string where)
    {
        var actors = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (!root.TryGetProperty("actors", out JsonElement element))
        {
            foreach (string user in seed.Users)
            {
                actors[user] = user;
            }

            return actors;
        }

        foreach (JsonProperty actor in element.EnumerateObject())
        {
            string user = RequireString(actor.Value, "user", where);
            Require(seed.Users.Contains(user), where, $"actor \"{actor.Name}\" names unknown user \"{user}\"");
            actors[actor.Name] = user;
        }

        return actors;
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
            limits[limit.Name] = limit.Value.GetDouble();
        }

        return limits;
    }

    private static FlowStep ParseStep(JsonElement raw, string where, Dictionary<string, string?> actors)
    {
        Require(raw.ValueKind == JsonValueKind.Object, where, "must be an object");
        string dir = RequireString(raw, "dir", where);
        Require(Directions.Contains(dir), where, "\"dir\" must be c2s, s2c, http, barrier, drop or server-action");
        string? actor = raw.TryGetProperty("actor", out JsonElement a) ? a.GetString() : null;
        Require(actor is null || actors.ContainsKey(actor), where, $"unknown actor \"{actor}\"");
        Require(dir == "server-action" || actor is not null, where, "\"actor\" is required");

        switch (dir)
        {
            case "c2s":
                Require(raw.TryGetProperty("json", out JsonElement json) && json.ValueKind == JsonValueKind.Object, where, "\"json\" must be an object");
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
                    foreach (JsonProperty header in headers.EnumerateObject())
                    {
                        Require(!header.Name.Any(char.IsUpper), where, $"header \"{header.Name}\" must be lower case");
                    }
                }

                return new FlowStep(dir, actor, null, raw);

            case "server-action":
                string action = RequireString(raw, "action", where);
                Require(ServerActions.Contains(action), where, $"unknown server action \"{action}\"");
                Require(!ActorActions.Contains(action) || actor is not null, where, $"server action \"{action}\" needs an \"actor\"");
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
                case "conv":
                    Require(context.Conversations.ContainsKey(first), where, $"\"{match.Value}\" names an unknown conversation");
                    break;
                case "msg":
                    bool seeded = context.Conversations.TryGetValue(first, out long count)
                        && parts.Length == 3
                        && long.TryParse(parts[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long seq)
                        && seq >= 1 && seq <= count;
                    Require(seeded, where, $"\"{match.Value}\" is not a seeded message");
                    break;
                case "ref":
                    Require(context.Bound.Contains(argument), where, $"\"{match.Value}\" is used before its bind");
                    break;
            }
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
