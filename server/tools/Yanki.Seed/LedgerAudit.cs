using System.Buffers.Binary;
using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Yanki.Data.Modeling;

namespace Yanki.Seed;

/// <summary>The ledger <c>yanki-wsload</c> writes at the end of a run (<c>docs/load-tools.md</c>, "Kayıp denetimi").</summary>
internal sealed record Ledger(
    string Format,
    string RunId,
    DateTime TrafficStartUtc,
    DateTime EndUtc,
    IReadOnlyList<LedgerClient> Clients,
    IReadOnlyList<LedgerMessage> Messages);

/// <summary>One virtual client: a seeded user and the conversations it received anything in.</summary>
internal sealed record LedgerClient(long Ordinal, Guid UserId, bool Welcomed, IReadOnlyList<LedgerConversation> Conversations);

/// <summary>
/// What a client received in one conversation: every seq in <c>(W0, Contig]</c> and every seq in <c>Above</c>.
/// <c>W0</c> is the watermark of the client's first <c>/sync</c>: seqs up to it are history, not deliveries.
/// </summary>
internal sealed record LedgerConversation(Guid Id, long W0, long Contig, IReadOnlyList<long>? Above);

/// <summary>
/// One message as the generator saw it: the id (the same for every recipient, or the run is broken), the first
/// arrivals per delivery path summed over recipients, and the time of the first and of the last first arrival.
/// Path order: live, live while replaying, gap fill, catch-up, replay, re-broadcast, HTTP fill.
/// </summary>
internal sealed record LedgerMessage(Guid C, long S, Guid Id, DateTime FirstUtc, DateTime LastUtc, IReadOnlyList<long> Paths);

/// <summary>Audit options.</summary>
/// <param name="Margin">How far before the traffic start the SQL window opens.</param>
/// <param name="Deadline">When set: every expected delivery happens within this long of the message's creation.</param>
/// <param name="Kills">Kill times (UTC); a kill inside a message's deadline window restarts its clock (§1.3 item 4).</param>
/// <param name="WindowFrom">With <paramref name="WindowTo"/>: report the delivery paths of messages created in the window.</param>
/// <param name="WindowTo">End of that window.</param>
internal sealed record AuditOptions(TimeSpan Margin, TimeSpan? Deadline, IReadOnlyList<DateTime> Kills, DateTime? WindowFrom, DateTime? WindowTo);

/// <summary>Result of the loss audit.</summary>
internal sealed class AuditResult
{
    public long SqlMessages { get; set; }

    public long Expected { get; set; }

    public long Missing { get; set; }

    public long IdMismatches { get; set; }

    public long Phantoms { get; set; }

    public long DeadlineViolations { get; set; }

    public long[] Paths { get; } = new long[LedgerAudit.PathNames.Length];

    public long[] WindowPaths { get; } = new long[LedgerAudit.PathNames.Length];

    public long WindowMessages { get; set; }

    public List<string> MissingSamples { get; } = [];

    public bool Passed => Missing == 0 && IdMismatches == 0 && Phantoms == 0 && DeadlineViolations == 0;
}

/// <summary>
/// The loss criterion of plan §1.3: after the run settled, the set of <c>(conversation_id, seq, id)</c> SQL holds
/// for the run's window is compared with what every recipient received. Recipients are the ledger's welcomed
/// clients that are members of the conversation with <c>visible_from_seq ≤ seq</c>; a seq at or below the client's
/// first watermark is history. Missing and duplicate deliveries are counted apart: missing ones here,
/// duplicates by the generator, whose verdict fails on a WebSocket duplicate; both must be 0.
/// </summary>
internal static class LedgerAudit
{
    public const string Format = "yanki-wsload-ledger/1";

    public static readonly string[] PathNames = ["live", "liveDuringReplay", "gapFill", "catchUp", "replay", "rebroadcast", "http", "unknown"];

    public static async Task<Ledger> ReadAsync(string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = File.OpenRead(path);
        Ledger ledger = await JsonSerializer.DeserializeAsync(stream, SeedJson.Default.Ledger, cancellationToken)
            ?? throw new InvalidDataException("The ledger is empty.");
        if (ledger.Format != Format)
        {
            throw new InvalidDataException($"The ledger format '{ledger.Format}' is not '{Format}'.");
        }

        return ledger;
    }

    public static async Task<AuditResult> RunAsync(SeedDatabase database, Ledger ledger, AuditOptions options, CancellationToken cancellationToken)
    {
        DateTime from = ledger.TrafficStartUtc - options.Margin;
        var messages = new List<SqlMessage>();
        await using (SqlConnection connection = await database.OpenAsync(cancellationToken))
        {
            await using var command = new SqlCommand(
                "SELECT conversation_id, seq, id, created_at FROM dbo.messages WITH (FORCESEEK) WHERE id >= @lo;",
                connection)
            { CommandTimeout = 0 };
            command.Parameters.Add("@lo", SqlDbType.Binary, 16).Value = LowerBound(from);
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                byte[] id = new byte[16];
                reader.GetBytes(2, 0, id, 0, 16);
                messages.Add(new SqlMessage(reader.GetGuid(0), reader.GetInt64(1), MessageIdStorage.FromBytes(id), DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc)));
            }
        }

        Dictionary<Guid, List<(Guid User, long VisibleFrom)>> members = await ReadMembersAsync(database, messages.Select(m => m.Conversation).Distinct().ToList(), cancellationToken);
        return Compare(ledger, messages, members, options, from);
    }

    /// <summary>The comparison itself, separate from SQL so its rules are testable.</summary>
    internal static AuditResult Compare(
        Ledger ledger,
        IReadOnlyList<SqlMessage> messages,
        IReadOnlyDictionary<Guid, List<(Guid User, long VisibleFrom)>> members,
        AuditOptions options,
        DateTime windowStart)
    {
        var result = new AuditResult { SqlMessages = messages.Count };
        var clients = ledger.Clients.Where(c => c.Welcomed).ToDictionary(c => c.UserId);
        var received = new Dictionary<(Guid User, Guid Conversation), LedgerConversation>();
        var above = new Dictionary<(Guid User, Guid Conversation), HashSet<long>>();
        foreach (LedgerClient client in clients.Values)
        {
            foreach (LedgerConversation conversation in client.Conversations)
            {
                received[(client.UserId, conversation.Id)] = conversation;
                if (conversation.Above is { Count: > 0 } extra)
                {
                    above[(client.UserId, conversation.Id)] = [.. extra];
                }
            }
        }

        var seen = new Dictionary<(Guid Conversation, long Seq), LedgerMessage>();
        foreach (LedgerMessage message in ledger.Messages)
        {
            seen[(message.C, message.S)] = message;
        }

        var inSql = new HashSet<(Guid, long)>();
        foreach (SqlMessage message in messages)
        {
            inSql.Add((message.Conversation, message.Seq));
            seen.TryGetValue((message.Conversation, message.Seq), out LedgerMessage? observed);
            if (observed is not null && observed.Id != message.Id)
            {
                result.IdMismatches++;
            }

            bool inWindow = options.WindowFrom is { } wf && options.WindowTo is { } wt && message.CreatedAt >= wf && message.CreatedAt <= wt;
            if (observed is not null)
            {
                for (int p = 0; p < result.Paths.Length && p < observed.Paths.Count; p++)
                {
                    result.Paths[p] += observed.Paths[p];
                    if (inWindow)
                    {
                        result.WindowPaths[p] += observed.Paths[p];
                    }
                }
            }

            if (inWindow)
            {
                result.WindowMessages++;
            }

            if (!members.TryGetValue(message.Conversation, out List<(Guid User, long VisibleFrom)>? list))
            {
                continue;
            }

            bool anyExpected = false;
            foreach ((Guid user, long visibleFrom) in list)
            {
                if (visibleFrom > message.Seq || !clients.ContainsKey(user))
                {
                    continue;
                }

                received.TryGetValue((user, message.Conversation), out LedgerConversation? state);
                if (state is not null && message.Seq <= state.W0)
                {
                    continue;
                }

                result.Expected++;
                anyExpected = true;
                bool got = state is not null
                    && ((message.Seq > state.W0 && message.Seq <= state.Contig)
                        || (above.TryGetValue((user, message.Conversation), out HashSet<long>? extra) && extra.Contains(message.Seq)));
                if (!got)
                {
                    result.Missing++;
                    if (result.MissingSamples.Count < 20)
                    {
                        result.MissingSamples.Add(string.Create(
                            CultureInfo.InvariantCulture,
                            $"client {clients[user].Ordinal}: conversation {message.Conversation:D} seq {message.Seq}"));
                    }
                }
            }

            if (anyExpected && options.Deadline is { } deadline && observed is not null && observed.LastUtc > DeadlineOf(message.CreatedAt, deadline, options.Kills))
            {
                result.DeadlineViolations++;
            }
        }

        // A message the generator saw in the run window that SQL does not hold.
        foreach (LedgerMessage message in ledger.Messages)
        {
            if (Yanki.Core.Ids.UuidV7.TimeOf(message.Id).UtcDateTime >= windowStart && !inSql.Contains((message.C, message.S)))
            {
                result.Phantoms++;
            }
        }

        return result;
    }

    /// <summary>
    /// <c>created + deadline</c>; a kill between the creation and that moment restarts the clock at the kill
    /// (docs/load-tools.md: messages created before <c>t_kill</c> are due by <c>t_kill + 10 s</c>).
    /// </summary>
    internal static DateTime DeadlineOf(DateTime created, TimeSpan deadline, IReadOnlyList<DateTime> kills)
    {
        DateTime due = created + deadline;
        foreach (DateTime kill in kills.Order())
        {
            if (kill >= created && kill <= due)
            {
                due = kill + deadline;
            }
        }

        return due;
    }

    public static void Write(AuditResult result, Ledger ledger, AuditOptions options, Stream destination)
    {
        using var json = new Utf8JsonWriter(destination, new JsonWriterOptions { Indented = true });
        json.WriteStartObject();
        json.WriteString("tool", "yanki-seed audit");
        json.WriteString("runId", ledger.RunId);
        json.WriteString("trafficStartUtc", ledger.TrafficStartUtc);
        json.WriteNumber("clients", ledger.Clients.Count(c => c.Welcomed));
        json.WriteNumber("clientsNeverWelcomed", ledger.Clients.Count(c => !c.Welcomed));
        json.WriteNumber("sqlMessages", result.SqlMessages);
        json.WriteNumber("expectedDeliveries", result.Expected);
        json.WriteNumber("missing", result.Missing);
        json.WriteNumber("idMismatches", result.IdMismatches);
        json.WriteNumber("phantoms", result.Phantoms);
        if (options.Deadline is { } deadline)
        {
            json.WriteNumber("deadlineSeconds", deadline.TotalSeconds);
            json.WriteNumber("deadlineViolations", result.DeadlineViolations);
        }

        WritePaths(json, "firstArrivalsByPath", result.Paths);
        if (options.WindowFrom is { } wf && options.WindowTo is { } wt)
        {
            json.WriteStartObject("window");
            json.WriteString("fromUtc", wf);
            json.WriteString("toUtc", wt);
            json.WriteNumber("messages", result.WindowMessages);
            WritePaths(json, "firstArrivalsByPath", result.WindowPaths);
            json.WriteEndObject();
        }

        json.WriteStartArray("missingSamples");
        foreach (string sample in result.MissingSamples)
        {
            json.WriteStringValue(sample);
        }

        json.WriteEndArray();
        json.WriteBoolean("passed", result.Passed);
        json.WriteEndObject();
    }

    private static void WritePaths(Utf8JsonWriter json, string name, long[] paths)
    {
        json.WriteStartObject(name);
        for (int p = 0; p < PathNames.Length; p++)
        {
            json.WriteNumber(PathNames[p], paths[p]);
        }

        json.WriteEndObject();
    }

    /// <summary>The smallest stored message id whose UUIDv7 time is at or after <paramref name="from"/>.</summary>
    internal static byte[] LowerBound(DateTime from)
    {
        long ms = new DateTimeOffset(from, TimeSpan.Zero).ToUnixTimeMilliseconds();
        byte[] bytes = new byte[16];
        Span<byte> time = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(time, ms);
        time[2..].CopyTo(bytes);
        return bytes;
    }

    private static async Task<Dictionary<Guid, List<(Guid User, long VisibleFrom)>>> ReadMembersAsync(
        SeedDatabase database,
        List<Guid> conversations,
        CancellationToken cancellationToken)
    {
        var members = new Dictionary<Guid, List<(Guid, long)>>();
        await using SqlConnection connection = await database.OpenAsync(cancellationToken);
        foreach (Guid[] chunk in conversations.Chunk(500))
        {
            await using var command = new SqlCommand(
                """
                SELECT cm.conversation_id, cm.user_id, cm.visible_from_seq
                FROM dbo.conversation_members AS cm
                JOIN OPENJSON(@ids) WITH (id uniqueidentifier '$') AS j ON j.id = cm.conversation_id;
                """,
                connection)
            { CommandTimeout = 0 };
            command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(chunk, SeedJson.Default.GuidArray);
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                Guid conversation = reader.GetGuid(0);
                if (!members.TryGetValue(conversation, out List<(Guid, long)>? list))
                {
                    list = [];
                    members[conversation] = list;
                }

                list.Add((reader.GetGuid(1), reader.GetInt64(2)));
            }
        }

        return members;
    }

    internal readonly record struct SqlMessage(Guid Conversation, long Seq, Guid Id, DateTime CreatedAt);
}
