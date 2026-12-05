using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Yanki.ContractTests.Flows;
using Yanki.ContractTests.Flows.Runner;
using Yanki.Core.Configuration;
using Yanki.Data;
using Yanki.Protocol.V1;
using Yanki.Realtime.Protocol;
using Yanki.Testing.Realtime;

namespace Yanki.ContractTests.Seams;

/// <summary>
/// Where two M3 packages meet and no flow already shows it, on the real composition root over SQL (the flows' host,
/// <see cref="ServerFlowHostBuilder"/>, seeded through the product's batches by <see cref="SqlFlowSeeder"/>): what one
/// package writes and another reads. One test per seam. The search feed seeing an edit and a delete is
/// <c>Yanki.IntegrationTests.Search.SearchEndToEndTests</c> (the product's batches since m3-integration); the member
/// count behind K6's rule is <c>TeamStoreTests</c> (P20 ak); a hint crossing the mesh is
/// <c>Yanki.IntegrationTests.Integration.M3MeshSeamTests</c>.
/// </summary>
public sealed class M3SeamTests(M3SeamTests.Database database) : IClassFixture<M3SeamTests.Database>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    /// <summary>
    /// P19 (a): M2 data in SQL (rows as M2 wrote them, no M3 column set) answers M2's bytes on the history page, the
    /// change page and the <c>/sync</c> row, with the one change M3 allows: <c>,"thread":{}</c> on every root and the
    /// page's <c>,"myReactions":{}</c>; M4 (T16) adds the row's <c>,"joinedAt":…</c> at its end (m4-contract-list re-pinned
    /// it). The fakes' byte test (<c>M2AnswerBytesTests</c>) pins the mapping; this pins the SQL reader under it.
    /// </summary>
    [Fact]
    public async Task M2_rows_in_sql_answer_the_m2_bytes_with_only_the_m3_envelope_added()
    {
        if (Database.Skipped)
        {
            return;
        }

        using var cts = new CancellationTokenSource(Deadline);
        await using Seeded seeded = await SeedAsync(
            """{"users":["alice","bob"],"conversations":[{"name":"g","type":"group","owner":"alice","members":["alice","bob"],"messages":[{"sender":"alice","count":1},{"sender":"bob","count":1}],"deleted":[2]}]}""",
            cts.Token);
        using HttpClient alice = seeded.Http("alice");
        string g = seeded.Conversation("g");
        (string m1, string m2) = (seeded.Message("g", 1), seeded.Message("g", 2));
        (string a, string b) = (seeded.User("alice"), seeded.User("bob"));

        JsonElement history = await GetAsync(alice, $"/api/v1/conversations/{g}/messages", cts.Token);
        JsonElement first = history.GetProperty("messages")[0];
        JsonElement second = history.GetProperty("messages")[1];
        string row1 = $$$"""{"id":"{{{m1}}}","conversationId":"{{{g}}}","seq":"1","senderId":"{{{a}}}","clientMsgId":"{{{Text(first, "clientMsgId")}}}","createdAt":"{{{Text(first, "createdAt")}}}","body":"seed 1","thread":{}}""";
        string row2 = $$$"""{"id":"{{{m2}}}","conversationId":"{{{g}}}","seq":"2","senderId":"{{{b}}}","clientMsgId":"{{{Text(second, "clientMsgId")}}}","createdAt":"{{{Text(second, "createdAt")}}}","rev":"1","deletedAt":"{{{Text(second, "deletedAt")}}}","thread":{}}""";
        Assert.Equal($$$"""{"messages":[{{{row1}}},{{{row2}}}],"rangeFrom":"1","rangeTo":"2","hasMore":false,"myReactions":{}}""", history.GetRawText());

        JsonElement changes = await GetAsync(alice, $"/api/v1/conversations/{g}/changes?sinceRev=0", cts.Token);
        Assert.Equal($$$"""{"changes":[{{{row2}}}],"rangeFromRev":"1","rangeToRev":"1","hasMore":false,"myReactions":{}}""", changes.GetRawText());

        JsonElement sync = await GetAsync(alice, "/api/v1/sync", cts.Token);
        JsonElement group = Assert.Single(sync.GetProperty("conversations").EnumerateArray());
        Assert.Equal(
            $$"""{"id":"{{g}}","type":"group","lastSeq":"2","lastRev":"1","lastReadSeq":"1","visibleFromSeq":"1","membersRev":"1","role":"owner","lastMessageAt":"{{Text(group, "lastMessageAt")}}","joinedAt":"{{Text(group, "joinedAt")}}"}""",
            group.GetRawText());
    }

    /// <summary>
    /// The thread summary (written by the send batch into <c>thread_meta</c>) and the reaction summary (written by the
    /// reaction batch into the message row) read the same through every path that carries the root: the history page, the
    /// change page, the thread page's root and the WebSocket replay.
    /// </summary>
    [Fact]
    public async Task Thread_and_reaction_summaries_read_the_same_on_every_path()
    {
        if (Database.Skipped)
        {
            return;
        }

        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        await using Seeded seeded = await SeedAsync(
            """
            {"users":["alice","bob"],"conversations":[{"name":"g","type":"group","owner":"alice","members":["alice","bob"],
             "messages":[{"sender":"alice","count":1},{"sender":"bob","count":2,"parent":1}],
             "reactions":[{"seq":1,"user":"alice","emoji":"👍"},{"seq":1,"user":"bob","emoji":"👍"},{"seq":1,"user":"bob","emoji":"🎉"}]}]}
            """,
            ct);
        using HttpClient bob = seeded.Http("bob");
        string g = seeded.Conversation("g");
        string root = seeded.Message("g", 1);

        JsonElement fromHistory = (await GetAsync(bob, $"/api/v1/conversations/{g}/messages", ct)).GetProperty("messages")[0];
        JsonElement fromChanges = Assert.Single((await GetAsync(bob, $"/api/v1/conversations/{g}/changes?sinceRev=0", ct)).GetProperty("changes").EnumerateArray());
        JsonElement fromThread = (await GetAsync(bob, $"/api/v1/conversations/{g}/threads/{root}", ct)).GetProperty("root");

        await using RealtimeTestClient client = await seeded.Host.ConnectAsync(ct);
        await client.SendTextAsync(
            $$"""{"rid":"{{Guid.NewGuid():D}}","hello":{"protoVersion":1,"token":"{{seeded.World.Tokens["bob"]}}","since":{"{{g}}":"0"},"sinceRev":{"{{g}}":"0"}""" + "}}",
            ct);
        JsonElement? fromReplay = null;
        while (true)
        {
            ServerFrame frame = await client.ExpectFrameAsync(ct);
            if (frame.BodyCase == ServerFrame.BodyOneofCase.ReplayComplete)
            {
                break;
            }

            JsonElement json = Json(FrameCodec.ToJson(frame));
            if (json.TryGetProperty("messageAppended", out JsonElement appended) && Text(appended.GetProperty("message"), "id") == root)
            {
                fromReplay = appended.GetProperty("message");
            }
        }

        Assert.Equal("""{"replyCount":2,"lastReplySeq":"3","lastReplyAt":"…"}""", Masked(fromHistory.GetProperty("thread")));
        Assert.Equal(2, fromHistory.GetProperty("reactions").GetArrayLength()); // 👍 by two, 🎉 by one
        Assert.NotNull(fromReplay);
        foreach ((string path, JsonElement message) in new[] { ("changes", fromChanges), ("thread page", fromThread), ("replay", fromReplay.Value) })
        {
            // The time is the same instant in both encodings, but the wire's timestamp and the HTTP text may differ in digits.
            Assert.Equal(Masked(fromHistory.GetProperty("thread")), Masked(message.GetProperty("thread")));
            Assert.Equal(
                DateTimeOffset.Parse(Text(fromHistory.GetProperty("thread"), "lastReplyAt"), CultureInfo.InvariantCulture),
                DateTimeOffset.Parse(Text(message.GetProperty("thread"), "lastReplyAt"), CultureInfo.InvariantCulture));
            Assert.True(JsonNode.DeepEquals(Node(fromHistory, "reactions"), Node(message, "reactions")), $"{path}: reactions {message.GetProperty("reactions")}");
            Assert.Equal("3", Text(message, "rev"));
        }
    }

    /// <summary>
    /// P20 (d), (bt): a moderator's delete over the WebSocket (hub → chat use case → delete batch) writes its
    /// <c>message.moderator_delete</c> row in the same transaction, with the actor and the address the connection's
    /// transport reported.
    /// </summary>
    [Fact]
    public async Task A_moderator_delete_over_the_websocket_writes_its_audit_row_with_the_connections_address()
    {
        if (Database.Skipped)
        {
            return;
        }

        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        await using Seeded seeded = await SeedAsync(
            """
            {"users":["alice","bob"],
             "teams":[{"name":"t","members":[{"user":"alice","role":"owner"},"bob"]}],
             "conversations":[{"name":"general","type":"channel","team":"t","general":true,"members":["alice","bob"]},
              {"name":"ch","type":"channel","team":"t","title":"Kanal","owner":"bob","members":[{"user":"alice","role":"admin"},{"user":"bob","role":"owner"}],
               "messages":[{"sender":"bob","count":1}]}]}
            """,
            ct);
        IPAddress address = IPAddress.Parse("192.0.2.10"); // TEST-NET-1
        await using RealtimeTestClient alice = await seeded.Host.ConnectFromAsync(address, ct);
        await alice.HandshakeAsync(seeded.World.Tokens["alice"], ct);
        string message = seeded.Message("ch", 1);
        await alice.SendTextAsync($$$"""{"rid":"{{{Guid.NewGuid():D}}}","deleteMessage":{"conversationId":"{{{seeded.Conversation("ch")}}}","messageId":"{{{message}}}"}}""", ct);
        ServerFrame ack;
        do
        {
            ack = await alice.ExpectFrameAsync(ct);
        }
        while (ack.BodyCase != ServerFrame.BodyOneofCase.Ack && ack.BodyCase != ServerFrame.BodyOneofCase.Error);
        Assert.Equal(ServerFrame.BodyOneofCase.Ack, ack.BodyCase);

        await using SqlConnection connection = await seeded.Host.Services.GetRequiredService<SqlConnectionSource>().OpenAsync(ct);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT action, actor_id, target_type, target_id, ip_address FROM dbo.audit_logs WHERE target_id = @m;";
        command.Parameters.AddWithValue("@m", message);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct), "no audit row");
        Assert.Equal(
            ("message.moderator_delete", Guid.Parse(seeded.User("alice")), "message", "192.0.2.10"),
            (reader.GetString(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(4)));
        Assert.False(await reader.ReadAsync(ct), "more than one audit row");
    }

    /// <summary>
    /// P17 (c), P20 (az): with the loss audit on, a session's first <c>/sync</c> of the day makes its <c>loss_audits</c> row
    /// (the <c>/sync</c> endpoint reports, the recorder queues, its writer writes), and a digest request counts on the same row.
    /// </summary>
    [Fact]
    public async Task A_sync_makes_the_session_days_loss_audit_row_and_a_digest_request_counts_on_it()
    {
        if (Database.Skipped)
        {
            return;
        }

        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        await using Seeded seeded = await SeedAsync(
            """{"users":["alice","bob"],"conversations":[{"name":"g","type":"group","owner":"alice","members":["alice","bob"],"messages":[{"sender":"alice","count":2}]}]}""",
            ct,
            services => services.PostConfigure<OperationsOptions>(o => o.LossAuditEnabled = true));
        using HttpClient alice = seeded.Http("alice");
        Guid user = Guid.Parse(seeded.User("alice"));

        await GetAsync(alice, "/api/v1/sync", ct);
        Assert.Equal(0, await WaitForRowAsync(seeded, user, static requests => requests == 0, ct));

        await GetAsync(alice, $"/api/v1/conversations/{seeded.Conversation("g")}/audit?fromSeq=1&toSeq=2", ct);
        Assert.Equal(1, await WaitForRowAsync(seeded, user, static requests => requests == 1, ct));
    }

    private static async Task<int> WaitForRowAsync(Seeded seeded, Guid user, Func<int, bool> done, CancellationToken cancellationToken)
    {
        var connections = seeded.Host.Services.GetRequiredService<SqlConnectionSource>();
        while (true)
        {
            await using (SqlConnection connection = await connections.OpenAsync(cancellationToken))
            await using (SqlCommand command = connection.CreateCommand())
            {
                command.CommandText = "SELECT COUNT(*), MAX(requests) FROM dbo.loss_audits WHERE user_id = @u AND day = CONVERT(date, SYSUTCDATETIME());";
                command.Parameters.AddWithValue("@u", user);
                await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                Assert.True(reader.GetInt32(0) <= 1, "more than one row for the session-day");
                if (reader.GetInt32(0) == 1 && done(reader.GetInt32(1)))
                {
                    return reader.GetInt32(1);
                }
            }

            await Task.Delay(100, cancellationToken);
        }
    }

    private async Task<Seeded> SeedAsync(string seed, CancellationToken cancellationToken, Action<IServiceCollection>? configure = null)
    {
        using JsonDocument flow = JsonDocument.Parse(
            $$"""{"format":2,"featureLevel":3,"description":"seam","seed":{{seed}},"steps":[{"actor":"alice","dir":"barrier"}]}""");
        FlowFixture fixture = FlowFixtureParser.ParseV2("seam.json", flow.RootElement.Clone());
        var builder = new ServerFlowHostBuilder { ConnectionString = database.ConnectionString, Seeder = new SqlFlowSeeder(), ConfigureServices = configure };
        var host = (ServerFlowHost)await builder.StartAsync(fixture);
        try
        {
            return new Seeded(host, await host.PrepareAsync(fixture, cancellationToken));
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string path, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client.GetAsync(new Uri(path, UriKind.Relative), cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"GET {path}: {(int)response.StatusCode} {body}");
        return Json(body);
    }

    private static JsonElement Json(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static JsonNode? Node(JsonElement message, string property) =>
        message.TryGetProperty(property, out JsonElement value) ? JsonNode.Parse(value.GetRawText()) : null;

    private static string Text(JsonElement element, string property) =>
        element.GetProperty(property).ValueKind == JsonValueKind.String
            ? element.GetProperty(property).GetString()!
            : element.GetProperty(property).GetRawText();

    /// <summary>The summary with its time replaced by <c>…</c>, as written (int64 as the wire writes it).</summary>
    private static string Masked(JsonElement thread)
    {
        JsonObject node = JsonNode.Parse(thread.GetRawText())!.AsObject();
        node["lastReplyAt"] = "…";
        return node.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>A seeded host and the ids the seed chose.</summary>
    private sealed class Seeded(ServerFlowHost host, FlowWorld world) : IAsyncDisposable
    {
        public ServerFlowHost Host { get; } = host;

        public FlowWorld World { get; } = world;

        public string User(string name) => World.Users[name].ToString("D");

        public string Conversation(string name) => World.Conversations[name].ToString("D");

        public string Message(string conversation, long seq) => World.Messages[(conversation, seq)].ToString("D");

        public HttpClient Http(string actor)
        {
            HttpClient client = Host.CreateHttpClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", World.Tokens[actor]);
            return client;
        }

        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    /// <summary>The class's throw-away database.</summary>
    public sealed class Database : IAsyncLifetime
    {
        private FlowTestDatabase? _database;

        public static bool Skipped => ContractFlowTests.Database.Skipped;

        public string ConnectionString => _database?.ConnectionString ?? throw new InvalidOperationException("No database.");

        public async Task InitializeAsync()
        {
            if (!Skipped)
            {
                _database = await FlowTestDatabase.CreateAsync(CancellationToken.None);
            }
        }

        public async Task DisposeAsync()
        {
            if (_database is not null)
            {
                await _database.DisposeAsync();
            }
        }
    }
}
