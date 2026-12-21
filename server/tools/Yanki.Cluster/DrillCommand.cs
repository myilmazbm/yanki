using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Yanki.Cluster;

/// <summary>
/// M5 (m5-measure-drill, docs/m5-plan.md exit line 4): the drill run on the measurement rig. Two <c>api</c> nodes of a
/// cluster that is up, mesh on, LiveKit as in <see cref="LoadCommand"/> with both nodes configured with it, and
/// <c>yanki-wsload drill</c> (a handful of clients that do on the wire what a device does, each step once, timed). The
/// steps that the clients cannot make themselves they ask of this driver through files in the run's <c>control</c>
/// folder (<c>&lt;n&gt;.req</c>, one line; answered by <c>&lt;n&gt;.done</c>, "ok &lt;utc&gt; &lt;result&gt;" or "error
/// &lt;reason&gt;"): <c>kill &lt;node index&gt;</c> (TerminateProcess, as <c>kill</c> does), <c>room &lt;call id&gt;</c> (the
/// call room's LiveKit id, or "none"), <c>joined &lt;call id&gt; &lt;user id&gt;</c> (a signed <c>participant_joined</c> to
/// node 0, <see cref="MediaServer.PostParticipantJoinedAsync"/>), <c>delete-room &lt;call id&gt;</c> (LiveKit's
/// <c>DeleteRoom</c>), <c>seats &lt;call id&gt;</c> (from SQL: how many seats are joined and how many hold a media session
/// the driver posted; no ids). <c>--media-webhook off</c> runs LiveKit without a webhook (every webhook lost, step c);
/// <c>--mesh-faults</c> runs both nodes as <c>yanki-testnode --testnode-mesh-faults &lt;control&gt;</c>, so a client drops the
/// mesh link by creating <c>control\partition</c> (step d's second case). The report (<c>yanki-e2e-drill/1</c>) carries the
/// clients' step report, the driver's actions with their times, the conditions, what LiveKit saw and each node's call-job
/// and mesh-link counters from its dump (<c>nodeCounters</c>); each node's log is copied into the run folder
/// (<c>node-logs-&lt;i&gt;</c>). Exit 0 every step
/// within its bound, 1 a step outside it or failed, 3 the run could not be made.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class DrillCommand
{
    public static async Task<int> RunAsync(ClusterArguments arguments, CancellationToken cancellationToken)
    {
        ClusterDescription cluster = ClusterCommands.Load(arguments);
        string steps = arguments.String("--steps") ?? throw new UsageException("drill needs --steps (a1,a2,b1,b2,c1,c2,d1,d2,d3,d4).");
        int users = arguments.Int("--users", 400);
        string webhook = arguments.String("--media-webhook") ?? "on";
        bool meshFaults = arguments.Has("--mesh-faults");
        string? reportPath = arguments.String("--report");
        if (arguments.String("--media") is null)
        {
            throw new UsageException("drill needs --media <livekit-server.exe>: a call is placed on a media node.");
        }

        if (webhook is not ("on" or "off"))
        {
            throw new UsageException("--media-webhook is on or off.");
        }

        if (cluster.Nodes.Count < 2)
        {
            throw new UsageException("drill needs a cluster of two or more nodes.");
        }

        byte[] secret = ClusterCommands.Secret();
        string runId = RunSupport.NewRunId("drill");
        string folder = RunSupport.RunFolder(cluster, runId);
        string control = Path.Combine(folder, "control");
        Directory.CreateDirectory(control);
        reportPath ??= Path.Combine(folder, "drill-report.json");
        await using MediaServer media = MediaServer.From(arguments, folder)!;
        media.WebhookOff = webhook == "off";
        ClusterCommands.Unused(arguments);
        List<NodeInfo> nodes = [.. cluster.Nodes.Take(2)];
        Console.WriteLine($"Drill run {runId}: steps {steps}, 2 nodes, mesh on, webhook {webhook}{(meshFaults ? ", mesh fault switch" : string.Empty)}; files in {folder}");

        await ClusterCommands.StopAllAsync(cluster, cancellationToken);
        await RunSupport.WaitPastSeedAsync(cluster, cancellationToken);
        await media.StartAsync(cluster, nodes[0], nodes[0].Affinity, cancellationToken);
        var actions = new List<(string Request, string Answer)>();
        try
        {
            foreach (NodeInfo node in nodes)
            {
                List<string> options = meshFaults ? ["--testnode-mesh-faults", control] : [];
                var launch = new NodeLaunch(meshFaults ? "yanki-testnode" : "yanki", node.Role, options, media.NodeSettings(node));
                await ClusterCommands.StartNodesAsync(cluster, [node], secret, mesh: true, runId, null, cancellationToken, launch);
            }

            string sqlMask = await RunSupport.ApplySqlAffinityAsync(cluster, cancellationToken);
            string wsReport = Path.Combine(folder, "wsload-drill.json");
            List<string> wsArguments =
            [
                "drill",
                "--endpoints", string.Join(",", nodes.Select(static n => n.WsUrl)),
                "--users", users.ToString(CultureInfo.InvariantCulture),
                "--steps", steps,
                "--control", control,
                "--report", wsReport,
            ];
            ulong? generatorMask = cluster.Affinity.Generator is { } g ? Native.ParseHex(g) : null;
            int wsExit;
            using (ToolProcess generator = ToolProcess.Start("yanki-wsload", wsArguments, Path.Combine(folder, "wsload.log"), generatorMask))
            {
                Task<int> exited = generator.WaitAsync(cancellationToken);
                while (!exited.IsCompleted)
                {
                    await AnswerAsync(control, cluster, nodes, media, actions, SqlSide.ConnectionString(cluster.Database), cancellationToken);
                    await Task.WhenAny(exited, Task.Delay(50, cancellationToken));
                }

                wsExit = await exited;
            }

            await media.ReadRoomsAsync(cancellationToken);
            DateTime runStarted = Directory.GetCreationTimeUtc(folder);
            await ClusterCommands.StopAllAsync(cluster, cancellationToken);
            CopyLogs(nodes, folder, runStarted);
            string verdict = wsExit switch { 0 => "passed", 1 => "failed", _ => "invalid" };
            await using (FileStream file = File.Create(reportPath))
            await using (var json = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true }))
            {
                json.WriteStartObject();
                json.WriteString("tool", "yanki-cluster drill");
                json.WriteString("format", "yanki-e2e-drill/1");
                json.WriteString("runId", runId);
                json.WriteString("generatedUtc", DateTime.UtcNow);
                json.WriteString("verdict", verdict);
                json.WriteNumber("generatorExit", wsExit);
                json.WriteString("mediaWebhook", webhook);
                json.WriteString("serverProgram", meshFaults ? "yanki-testnode (--testnode-mesh-faults)" : "yanki");
                RunSupport.WriteConditions(json, cluster, string.Join("/", nodes.Select(static n => n.Affinity ?? "none")), sqlMask, nodes: 2, mesh: true);
                json.WriteStartArray("driverActions");
                foreach ((string request, string answer) in actions)
                {
                    json.WriteStartObject();
                    json.WriteString("request", request);
                    json.WriteString("answer", answer);
                    json.WriteEndObject();
                }

                json.WriteEndArray();
                media.Write(json);
                json.WriteStartObject("nodeCounters");
                foreach (NodeInfo node in nodes)
                {
                    WriteCounters(json, node);
                }

                json.WriteEndObject();
                RunSupport.CopyFrom(json, wsReport, "steps");
                json.WriteEndObject();
            }

            Console.WriteLine($"Drill run {runId}: {verdict.ToUpperInvariant()}");
            Console.WriteLine($"Report: {reportPath}");
            return wsExit switch { 0 => 0, 1 => 1, _ => 3 };
        }
        finally
        {
            await ClusterCommands.StopAllAsync(cluster, CancellationToken.None);
        }
    }

    /// <summary>Answers every request file in <paramref name="control"/>, oldest first.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failed action is answered as an error to the step that asked; the drill goes on.")]
    private static async Task AnswerAsync(string control, ClusterDescription cluster, List<NodeInfo> nodes, MediaServer media, List<(string, string)> actions, string connection, CancellationToken cancellationToken)
    {
        foreach (string path in Directory.GetFiles(control, "*.req").OrderBy(static p => p, StringComparer.Ordinal))
        {
            string request = (await File.ReadAllTextAsync(path, cancellationToken)).Trim();
            string[] parts = request.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string answer;
            try
            {
                string result = parts switch
                {
                    ["kill", var index] => Kill(cluster, nodes[int.Parse(index, CultureInfo.InvariantCulture)]),
                    ["room", var call] => await media.RoomSidAsync(call, cancellationToken) ?? "none",
                    ["joined", var call, var user] => await Joined(media, nodes[0], call, Guid.Parse(user, CultureInfo.InvariantCulture), cancellationToken),
                    ["delete-room", var call] => await DeleteRoom(media, call, cancellationToken),
                    ["seats", var call] => await Seats(connection, Guid.Parse(call, CultureInfo.InvariantCulture), cancellationToken),
                    _ => throw new InvalidOperationException("unknown request"),
                };
                answer = string.Create(CultureInfo.InvariantCulture, $"ok {DateTime.UtcNow:O} {result}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                answer = "error " + ex.GetType().Name + ": " + ex.Message;
            }

            string done = Path.ChangeExtension(path, ".done");
            await File.WriteAllTextAsync(done + ".tmp", answer, cancellationToken);
            File.Move(done + ".tmp", done, overwrite: true);
            File.Delete(path);
            actions.Add((request, answer));
            Console.WriteLine($"  drill: {request} -> {answer}");
        }
    }

    /// <summary>The call's joined seats and how many of them hold a media session this driver posted (<c>PA_drill_</c>).</summary>
    private static async Task<string> Seats(string connection, Guid call, CancellationToken cancellationToken)
    {
        await using var sql = new SqlConnection(connection);
        await sql.OpenAsync(cancellationToken);
        await using SqlCommand command = sql.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*), ISNULL(SUM(CASE WHEN media_session_id LIKE 'PA[_]drill[_]%' THEN 1 ELSE 0 END), 0) " +
            "FROM dbo.call_participants WHERE call_id = @call AND state = 2;";
        command.Parameters.AddWithValue("@call", call);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        int joined = reader.GetInt32(0);
        int posted = reader.GetInt32(1);
        return string.Create(CultureInfo.InvariantCulture, $"joined {joined} posted {posted}");
    }

    /// <summary>Copies each node's log files written since the run began into <c>node-logs-&lt;i&gt;</c> of the run folder.</summary>
    private static void CopyLogs(List<NodeInfo> nodes, string folder, DateTime since)
    {
        foreach (NodeInfo node in nodes)
        {
            string logs = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(node.DataDirectory)) ?? node.DataDirectory, "logs");
            if (!Directory.Exists(logs))
            {
                continue;
            }

            string target = Path.Combine(folder, "node-logs-" + node.Index.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(target);
            foreach (string file in Directory.GetFiles(logs).Where(f => File.GetLastWriteTimeUtc(f) >= since))
            {
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
            }
        }
    }

    /// <summary>The node's dump entries of the call jobs (<c>yanki.calls.jobs.*</c>) and the mesh links (<c>yanki.cluster.*</c>).</summary>
    private static void WriteCounters(Utf8JsonWriter json, NodeInfo node)
    {
        json.WriteStartArray(node.NodeId);
        if (node.DumpPath is { } path && File.Exists(path))
        {
            using JsonDocument dump = JsonDocument.Parse(File.ReadAllBytes(path));
            Walk(dump.RootElement, json);
        }

        json.WriteEndArray();
    }

    private static void Walk(JsonElement element, Utf8JsonWriter json)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            string? name = element.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String ? n.GetString()
                : element.TryGetProperty("instrument", out JsonElement i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
            if (name is not null && (name.StartsWith("yanki.calls.jobs.", StringComparison.Ordinal) || name.StartsWith("yanki.cluster.", StringComparison.Ordinal)))
            {
                element.WriteTo(json);
                return;
            }

            foreach (JsonProperty property in element.EnumerateObject())
            {
                Walk(property.Value, json);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                Walk(item, json);
            }
        }
    }

    private static string Kill(ClusterDescription cluster, NodeInfo node)
    {
        using System.Diagnostics.Process process = NodeHost.Find(node) ?? throw new InvalidOperationException($"{node.NodeId} is not running");
        (Stamp kill, Stamp exited) = NodeHost.Kill(node, process);
        cluster.Write();
        return string.Create(CultureInfo.InvariantCulture, $"{node.NodeId} killed at {kill.Utc:O}, exited {(exited.Utc - kill.Utc).TotalMilliseconds:F0} ms later");
    }

    private static async Task<string> Joined(MediaServer media, NodeInfo node, string call, Guid user, CancellationToken cancellationToken)
    {
        string sid = await media.RoomSidAsync(call, cancellationToken) ?? throw new InvalidOperationException("LiveKit holds no room for the call");
        int status = await media.PostParticipantJoinedAsync(node.HttpUrl, call, sid, user, cancellationToken);
        return status == 200 ? "posted" : throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"the node answered {status}"));
    }

    private static async Task<string> DeleteRoom(MediaServer media, string call, CancellationToken cancellationToken)
    {
        string sid = await media.RoomSidAsync(call, cancellationToken) ?? "none";
        await media.DeleteRoomAsync(call, cancellationToken);
        return "deleted " + sid;
    }
}
