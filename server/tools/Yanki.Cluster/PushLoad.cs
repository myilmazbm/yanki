using System.Buffers.Text;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Yanki.Cluster;

/// <summary>
/// M5's push measurement on the item-3 load (<c>load --push off|measure</c>; m5-push-finish, docs/load-tools.md): node 0
/// runs as the test node (<c>yanki-testnode</c>, the product's composition root) in both modes, so the two compare one
/// program. With <c>measure</c> push is on with a key made in the node's memory and a transport that accepts and drops
/// every request inside the node (nothing leaves the process, no address outside it is ever dialled); every seeded
/// session that is live gets one web push subscription (one key pair and one secret made for the run, an endpoint under
/// the reserved name <c>push.invalid</c>), so every push the rule decides is encrypted, signed and handed to the
/// transport. The subscriptions and the push rule's job (its cursor) are deleted before every run of either mode, the subscriptions
/// also after a <c>measure</c> run. After the
/// run the test node's record gives, over the generator's steady window, the node's processor time, the requests the
/// transport received per second, and the push meter's totals.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class PushLoad
{
    /// <summary>The reserved host of the seeded endpoints and the allow-list (RFC 6761: never resolves).</summary>
    public const string Host = "push.invalid";

    /// <summary>The push rule's job type (<c>PushRuleWorker.JobType</c>; the tool does not reference Yanki.Push).</summary>
    private const string RuleJobType = "push-rule";

    private PushLoad(string mode, string folder)
    {
        Mode = mode;
        DumpPath = Path.Combine(folder, "node-push.json");
        SubscriberPath = Path.Combine(folder, "push-subscriber.key");
    }

    /// <summary><c>off</c> or <c>measure</c>.</summary>
    public string Mode { get; }

    public string DumpPath { get; }

    /// <summary>The subscribers' private key and secret, made for the run (removed when the run ends).</summary>
    public string SubscriberPath { get; }

    public int Subscriptions { get; private set; }

    /// <summary>The option of <c>load --push</c>; null without it.</summary>
    public static PushLoad? From(ClusterArguments arguments, string folder)
    {
        string? mode = arguments.String("--push");
        if (mode is null)
        {
            return null;
        }

        return mode is "off" or "measure"
            ? new PushLoad(mode, folder)
            : throw new UsageException("--push must be off or measure.");
    }

    public NodeLaunch Launch(NodeInfo node)
    {
        List<string> options = ["--testnode-push", Mode, "--testnode-push-dump", DumpPath];
        if (Mode != "measure")
        {
            return new NodeLaunch("yanki-testnode", node.Role, options, []);
        }

        options.AddRange(["--testnode-push-subscriber", SubscriberPath]);
        return new NodeLaunch(
            "yanki-testnode",
            node.Role,
            options,
            [
                "Yanki:Push:Enabled=true",
                $"Yanki:Push:AllowedHosts:0={Host}",
                "Yanki:Push:Subject=mailto:push-load@corp.example",
                "Yanki:Push:DirectSend=false",

                // Validation wants a relay when DirectSend is off; the test node's transport replaces its client, and the
                // name does not resolve (RFC 6761).
                "Yanki:Push:Relay:Url=https://relay.invalid:9445",
                $"Yanki:Push:Relay:AllowedThumbprints:0={new string('A', 40)}",
            ]);
    }

    /// <summary>Deletes every subscription and the rule's job; with <c>measure</c>, makes the run's key and one subscription per live session.</summary>
    public async Task PrepareAsync(string connection, CancellationToken cancellationToken)
    {
        await using var sql = new SqlConnection(connection);
        await sql.OpenAsync(cancellationToken);
        await using (var delete = new SqlCommand("DELETE FROM dbo.web_push_subscriptions;", sql) { CommandTimeout = 600 })
        {
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        // The rule's job carries its cursor from the last run that had push on; without it the next owner starts from SQL
        // Server's clock, so every run starts from "now" instead of replaying up to a minute of an earlier run's messages.
        // The nodes are stopped here, so nothing holds the job.
        await using (var job = new SqlCommand("DELETE FROM dbo.jobs WHERE type = @type;", sql) { CommandTimeout = 600 })
        {
            job.Parameters.Add("@type", System.Data.SqlDbType.NVarChar, 64).Value = RuleJobType;
            await job.ExecuteNonQueryAsync(cancellationToken);
        }

        if (Mode != "measure")
        {
            return;
        }

        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] auth = RandomNumberGenerator.GetBytes(16);
        await File.WriteAllLinesAsync(SubscriberPath, [Base64Url.EncodeToString(key.ExportPkcs8PrivateKey()), Base64Url.EncodeToString(auth)], cancellationToken);
        ECParameters q = key.ExportParameters(false);
        byte[] p256dh = [0x04, .. q.Q.X!, .. q.Q.Y!];
        await using var insert = new SqlCommand(
            $"""
            INSERT INTO dbo.web_push_subscriptions (id, user_id, session_id, endpoint, p256dh, auth, registered_at)
            SELECT NEWID(), s.user_id, s.id, 'https://{Host}/s/' + CONVERT(varchar(36), NEWID()), @p256dh, @auth, SYSUTCDATETIME()
            FROM dbo.sessions AS s
            WHERE s.revoked_at IS NULL AND s.expires_at > SYSUTCDATETIME();
            """,
            sql) { CommandTimeout = 600 };
        insert.Parameters.Add("@p256dh", System.Data.SqlDbType.Binary, 65).Value = p256dh;
        insert.Parameters.Add("@auth", System.Data.SqlDbType.Binary, 16).Value = auth;
        Subscriptions = await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>After a <c>measure</c> run: the subscriptions and the run's key go (also after a failed run).</summary>
    public async Task CleanUpAsync(string connection, CancellationToken cancellationToken)
    {
        if (File.Exists(SubscriberPath))
        {
            File.Delete(SubscriberPath);
        }

        if (Mode != "measure")
        {
            return;
        }

        await using var sql = new SqlConnection(connection);
        await sql.OpenAsync(cancellationToken);
        await using var delete = new SqlCommand("DELETE FROM dbo.web_push_subscriptions;", sql) { CommandTimeout = 600 };
        await delete.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The <c>push</c> object of the report: the mode, the subscriptions, and over the steady window
    /// [<paramref name="steadyFrom"/>, <paramref name="steadyTo"/>] the node's processor time (in cores) and the requests
    /// the transport received per second; then the record's whole-run totals (the transport's checks, the meter).
    /// </summary>
    public void Write(Utf8JsonWriter json, DateTime steadyFrom, DateTime steadyTo)
    {
        json.WriteStartObject("push");
        json.WriteString("mode", Mode);
        json.WriteString("program", "yanki-testnode");
        json.WriteNumber("subscriptions", Subscriptions);
        if (!File.Exists(DumpPath))
        {
            json.WriteNull("record");
            json.WriteEndObject();
            return;
        }

        using FileStream stream = File.OpenRead(DumpPath);
        using JsonDocument document = JsonDocument.Parse(stream);
        JsonElement root = document.RootElement;
        var samples = root.GetProperty("samples").EnumerateArray()
            .Select(static s => (Utc: DateTime.Parse(s[0].GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal), Cpu: s[1].GetDouble(), Requests: s[2].GetInt64()))
            .Where(s => s.Utc >= steadyFrom && s.Utc <= steadyTo)
            .ToList();
        json.WriteStartObject("steady");
        json.WriteString("fromUtc", steadyFrom);
        json.WriteString("toUtc", steadyTo);
        if (samples.Count >= 2)
        {
            double seconds = (samples[^1].Utc - samples[0].Utc).TotalSeconds;
            json.WriteNumber("seconds", Math.Round(seconds, 1));
            json.WriteNumber("nodeCpuCores", Math.Round((samples[^1].Cpu - samples[0].Cpu) / 1000 / seconds, 3));
            json.WriteNumber("nodeCpuPercentOfMachine", Math.Round((samples[^1].Cpu - samples[0].Cpu) / 10 / seconds / root.GetProperty("processorCount").GetInt32(), 2));
            json.WriteNumber("sentPerSecond", Math.Round((samples[^1].Requests - samples[0].Requests) / seconds, 1));
        }
        else
        {
            json.WriteNull("seconds");
        }

        json.WriteEndObject();
        json.WritePropertyName("record");
        root.WriteTo(json);
        json.WriteEndObject();
    }

    /// <summary>The console line.</summary>
    public string Summary(string reportPath)
    {
        using FileStream stream = File.OpenRead(reportPath);
        using JsonDocument document = JsonDocument.Parse(stream);
        if (!document.RootElement.TryGetProperty("push", out JsonElement push) || !push.TryGetProperty("steady", out JsonElement steady)
            || !steady.TryGetProperty("nodeCpuCores", out JsonElement cores))
        {
            return "  Push: no record.";
        }

        return string.Create(CultureInfo.InvariantCulture, $"  Push {Mode}: node {cores.GetDouble():F3} cores, {steady.GetProperty("sentPerSecond").GetDouble():F1} pushes/s sent over the steady window.");
    }
}
