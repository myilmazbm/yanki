using System.Net.WebSockets;
using System.Text;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Files;
using Yanki.Core.Hosting;
using Yanki.Core.Sessions;
using Yanki.Core.Text;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Host;
using Yanki.Protocol.V1;
using Yanki.Realtime.Protocol;
using Yanki.Server;
using Yanki.Server.Hosting;
using Yanki.Testing.Realtime;
using ScanDetail = Yanki.Core.Domain.ScanDetail;
using ScanStatus = Yanki.Core.Domain.ScanStatus;

namespace Yanki.IntegrationTests.Integration;

/// <summary>
/// M4 (m4-files-message): the file message through the real composition root of <c>yanki.exe</c> (every module, real
/// SQL, real WebSockets) with this package's registration added, at the build's level 3 and at level 4 (the test helper
/// raises it): what a connection receives, the one refusal code, the empty edit, the verdict's publication on an
/// <c>api</c> node directly and through the job a <c>worker</c>-only node hands it, and the worst file message sent for
/// real. Completed uploads are seeded as the upload's complete leaves them (<see cref="FileMessageSeed"/>).
/// </summary>
public sealed class FileMessageHostTests(YankiDatabaseFixture fixture, Xunit.Abstractions.ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    /// <summary>
    /// A level-3 node and a level-4 node encode a file message alike (the server encodes an event once, whatever the
    /// receiver understands: docs/protocol.md "Düzey 3 istemci, düzey 4 sunucu"), and every connection of a node gets the
    /// same encoded frame. Only Welcome differs: the M4 fields, from the policy, on level 4 alone.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_level_3_connection_and_a_level_4_connection_receive_the_same_file_message()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        CancellationToken ct = cts.Token;
        await ExecuteAsync(
            "MERGE file_policy AS p USING (SELECT 1 AS id) AS s ON p.id = s.id " +
            "WHEN NOT MATCHED THEN INSERT (id, max_file_bytes, blocked_extensions, allow_unscanned_download, updated_at) VALUES (1, 52428800, 'exe', 1, SYSUTCDATETIME()) " +
            "WHEN MATCHED THEN UPDATE SET max_file_bytes = 52428800, allow_unscanned_download = 1;",
            ct);

        await using Node level3 = await Node.StartAsync(fixture, NodeFeatureLevel.M3, "api");
        await using Node level4 = await Node.StartAsync(fixture, NodeFeatureLevel.M4, "api");

        var frames = new List<(Welcome Welcome, ServerFrame First, ServerFrame Second)>();
        foreach (Node node in new[] { level3, level4 })
        {
            (Guid conversation, Guid sender, Guid other) = await GroupAsync($"levels{frames.Count}-", ct);
            Guid[] ids = await SeedAsync(ct, new FileMessageSeed.Row(conversation, sender) { Name = "plan.pdf", Size = 2048 });
            await using RealtimeTestClient alice = await node.ConnectAsync(sender, ct);
            await using RealtimeTestClient bob1 = await node.ConnectAsync(other, ct);
            await using RealtimeTestClient bob2 = await node.ConnectAsync(other, ct);
            Welcome welcome = node.LastWelcome!;

            Ack ack = await SendAsync(alice, conversation, "ek", ct, ids);
            Assert.True(ack.Seq > 0);
            ServerFrame first = await NextAsync(bob1, ServerFrame.BodyOneofCase.MessageAppended, ct);
            ServerFrame second = await NextAsync(bob2, ServerFrame.BodyOneofCase.MessageAppended, ct);
            frames.Add((welcome, first, second));
        }

        foreach ((Welcome _, ServerFrame first, ServerFrame second) in frames)
        {
            // One encoding per event: the same frame (its id included) reaches every connection.
            Assert.Equal(first, second);
            ChatMessage message = first.MessageAppended.Message;
            Assert.Equal(MessageKind.File, message.Kind);
            Attachment attachment = Assert.Single(message.Attachments);
            Assert.Equal(("plan.pdf", "application/pdf", 2048L, AttachmentState.Unspecified), (attachment.Name, attachment.MediaType, attachment.Size, attachment.State));
        }

        // The message object differs between the two nodes only in its ids and times.
        Assert.Equal(Shape(frames[0].First.MessageAppended.Message), Shape(frames[1].First.MessageAppended.Message));

        Welcome w3 = frames[0].Welcome;
        Welcome w4 = frames[1].Welcome;
        Assert.Equal((3u, 0u, false), (w3.FeatureLevel, w3.Limits.MaxFileBytes, w3.Limits.UnscannedDownloadAllowed));
        Assert.Equal((4u, 52_428_800u, true), (w4.FeatureLevel, w4.Limits.MaxFileBytes, w4.Limits.UnscannedDownloadAllowed));
        Assert.DoesNotContain("maxFileBytes", FrameCodec.ToJson(new ServerFrame { Welcome = w3 }), StringComparison.Ordinal);
    }

    /// <summary>The wire answers: the one refusal code, step 1 of a send, and the empty edit at levels 3 and 4.</summary>
    [RequiresSqlServerFact]
    public async Task The_refusal_code_and_the_empty_edit_on_the_wire()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        CancellationToken ct = cts.Token;
        await using Node level3 = await Node.StartAsync(fixture, NodeFeatureLevel.M3, "api");
        await using Node level4 = await Node.StartAsync(fixture, NodeFeatureLevel.M4, "api");
        (Guid conversation, Guid sender, _) = await GroupAsync("wire-", ct);
        Guid[] ids = await SeedAsync(ct, new FileMessageSeed.Row(conversation, sender));
        await using RealtimeTestClient on4 = await level4.ConnectAsync(sender, ct);
        await using RealtimeTestClient on3 = await level3.ConnectAsync(sender, ct);

        Assert.Equal(ErrorCode.AttachmentRejected, (await SendErrorAsync(on4, conversation, "x", ct, Guid.CreateVersion7())).Code);
        Assert.Equal(ErrorCode.InvalidFrame, (await SendErrorAsync(on4, conversation, string.Empty, ct)).Code);
        Assert.Equal(ErrorCode.InvalidFrame, (await SendErrorAsync(on4, conversation, "x", ct, ids[0], ids[0])).Code);
        Assert.Equal(ErrorCode.InvalidFrame, (await SendErrorAsync(on4, conversation, "x", ct, [.. Enumerable.Range(0, 11).Select(_ => Guid.CreateVersion7())])).Code);

        Ack file = await SendAsync(on4, conversation, "caption", ct, ids);
        Ack text = await SendAsync(on4, conversation, "text", ct);

        // Level 4: the caption may be emptied (a new rev); a text message refuses the empty body at 5b.
        Assert.Equal(1, (await EditAsync(on4, conversation, file.Id, string.Empty, ct)).Ack.Rev);
        Assert.Equal(ErrorCode.InvalidFrame, (await EditAsync(on4, conversation, text.Id, string.Empty, ct)).Error!.Code);

        // Level 3: the empty body is refused at step 1, as in M3, whatever the message.
        Assert.Equal(ErrorCode.InvalidFrame, (await EditAsync(on3, conversation, file.Id, string.Empty, ct)).Error!.Code);
    }

    /// <summary>
    /// T10 "Yayın" in two role layouts: an <c>api</c> node publishes a verdict it wrote directly and completes the job the
    /// write committed, so the members receive the rev once; a verdict written by a node without <c>api</c> does nothing
    /// more than the write, and an <c>api</c> node's handler publishes it from that job (the safety net).
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_verdict_reaches_the_members_directly_and_through_the_job()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        CancellationToken ct = cts.Token;
        await using Node api = await Node.StartAsync(fixture, NodeFeatureLevel.M4, "api");
        (Guid conversation, Guid sender, Guid other) = await GroupAsync("publish-", ct);
        Guid[] ids = await SeedAsync(ct, new FileMessageSeed.Row(conversation, sender), new FileMessageSeed.Row(conversation, sender));
        await using RealtimeTestClient alice = await api.ConnectAsync(sender, ct);
        await using RealtimeTestClient bob = await api.ConnectAsync(other, ct);
        Ack first = await SendAsync(alice, conversation, string.Empty, ct, ids[0]);
        Ack second = await SendAsync(alice, conversation, string.Empty, ct, ids[1]);

        IAttachmentVerdictWriter writer = api.App.Services.GetRequiredService<IAttachmentVerdictWriter>();

        // On an api node, as the check job does there: write, publish directly, then complete the committed job by its key
        // so that it does not publish the same rev again. Only if this node's handler claimed the job in the moment
        // between the write and the completion does the rev arrive a second time (harmless; then it is consumed here).
        VerdictPublication direct = (await writer.WriteAsync(Verdict(ids[0], ScanStatus.Clean), ct))!;
        await api.App.Services.GetRequiredService<IAttachmentVerdictPublisher>().PublishAsync(direct, ct);
        bool completed = await FileJobs.CompleteVerdictPublishAsync(api.App.Services.GetRequiredService<IJobQueue>(), direct, ct);
        for (int i = 0; i < (completed ? 1 : 2); i++)
        {
            ChatMessage published = (await NextAsync(bob, ServerFrame.BodyOneofCase.MessageChanged, ct)).MessageChanged.Message;
            Assert.Equal((first.Id, direct.Rev, AttachmentState.Clean), (published.Id, published.Rev, published.Attachments.Single().State));
        }

        // The job is gone from the queue: no row of its key is pending or running; completed here, it was never claimed.
        string key = FileJobs.VerdictPublishDedupeKey(direct);
        while (!completed && await JobsAsync(key, "state < 2", ct) > 0)
        {
            await Task.Delay(50, ct); // the handler completes its claim just after it published
        }

        Assert.Equal(0, await JobsAsync(key, "state < 2", ct));
        Assert.Equal(1, await JobsAsync(key, completed ? "state = 2 AND attempts = 0" : "state = 2", ct));

        // A worker-only node: the write alone; the api node's handler publishes it from the committed job. That this is
        // the next change bob receives also shows the direct rev was not published a second time.
        VerdictPublication handed = (await writer.WriteAsync(Verdict(ids[1], ScanStatus.Failed, ScanDetail.TimedOut), ct))!;
        ChatMessage changed = (await NextAsync(bob, ServerFrame.BodyOneofCase.MessageChanged, ct)).MessageChanged.Message;
        Assert.Equal((second.Id, handed.Rev, AttachmentState.Failed), (changed.Id, changed.Rev, changed.Attachments.Single().State));
        Assert.True(handed.Rev > direct.Rev);
    }

    /// <summary>
    /// The worst message of the frame-size test (<c>FileContractTests</c>) sent for real: the body and the metadata at their
    /// limits in the costliest characters, twenty mentions and everyone, ten attachments at their bounds, twenty of the
    /// longest emojis from twenty members, an edit, and a verdict. Every step is accepted and every frame a member receives
    /// fits <c>MaxFrameBytes</c>.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task The_worst_file_message_is_sent_edited_reacted_to_and_scanned_within_one_frame()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(60));
        CancellationToken ct = cts.Token;
        await using Node node = await Node.StartAsync(fixture, NodeFeatureLevel.M4, "api");
        Guid[] users = await fixture.CreateUsersAsync(21, "worst-", ct);
        GroupCreateResult group = await fixture.Resolve<IConversationWriter>().CreateGroupAsync(
            new GroupCreateRequest(users[0], Guid.NewGuid(), users[1..], "worst"), ct);
        Guid conversation = group.Conversation!.Id;
        Guid[] files = await SeedAsync(ct, [.. Enumerable.Range(0, FileContract.MaxAttachmentsPerMessage).Select(_ => WorstRow(conversation, users[0]))]);

        await using RealtimeTestClient sender = await node.ConnectAsync(users[0], ct);
        await using RealtimeTestClient member = await node.ConnectAsync(users[1], ct);
        char costly = Costliest(NameCandidates);
        string body = new(costly, 4_000);
        string metadata = "{\"k\":\"" + new string(Costliest("<>&'".ToCharArray()), 4_096 - 8) + "\"}";
        Assert.True(Encoding.UTF8.GetByteCount(metadata) <= 4_096);

        string rid = Guid.NewGuid().ToString("D");
        var send = new SendMessage { ConversationId = conversation.ToString("D"), ClientMsgId = Guid.NewGuid().ToString("D"), Body = body, Metadata = metadata };
        send.AttachmentIds.AddRange(files.Select(static f => f.ToString("D")));
        send.Mentions = new Mentions { Everyone = true };
        send.Mentions.UserIds.AddRange(users[1..].Select(static u => u.ToString("D")));
        await sender.SendAsync(new ClientFrame { Rid = rid, SendMessage = send }, ct);
        Ack ack = (await AnswerAsync(sender, rid, ct)).Ack ?? throw new InvalidOperationException("The worst send was refused.");
        Guid messageId = Guid.Parse(ack.Id);

        int largest = Encoded(await NextAsync(member, ServerFrame.BodyOneofCase.MessageAppended, ct));

        // Twenty of the longest emojis, one member each (the summary at its worst: 20 entries, 20 ids).
        IChatCommands commands = node.App.Services.GetRequiredService<IChatCommands>();
        string[] emojis = LongestEmojis(20);
        for (int i = 0; i < emojis.Length; i++)
        {
            ReactionOutcome reacted = await commands.ReactAsync(new ReactionCommand(users[i + 1], conversation, messageId, emojis[i], Add: true, 65_536), ct);
            Assert.Equal(ChatCommandStatus.Ok, reacted.Status);
            largest = Math.Max(largest, Encoded(await NextAsync(member, ServerFrame.BodyOneofCase.MessageChanged, ct)));
        }

        EditOutcome edited = await commands.EditAsync(
            new EditCommand(users[0], conversation, messageId, new string(costly, 3_999), new MessageMentions(users[1..], Everyone: true), 65_536), ct);
        Assert.Equal(ChatCommandStatus.Ok, edited.Status);
        largest = Math.Max(largest, Encoded(await NextAsync(member, ServerFrame.BodyOneofCase.MessageChanged, ct)));

        VerdictPublication verdict = (await node.App.Services.GetRequiredService<IAttachmentVerdictWriter>()
            .WriteAsync(Verdict(files[0], ScanStatus.Skipped, ScanDetail.NoProof), ct))!;
        await node.App.Services.GetRequiredService<IAttachmentVerdictPublisher>().PublishAsync(verdict, ct);
        ServerFrame scanned = await NextAsync(member, ServerFrame.BodyOneofCase.MessageChanged, ct);
        Assert.Equal(20, scanned.MessageChanged.Message.Reactions.Count);
        Assert.Equal(10, scanned.MessageChanged.Message.Attachments.Count);
        largest = Math.Max(largest, Encoded(scanned));

        output.WriteLine($"largest frame a member received: {largest} B of 65536");
        Assert.True(largest <= 65_536, $"largest frame {largest} B");
        Assert.True(largest > 40_000, $"the message is not near its worst: {largest} B");
    }

    /// <summary>The escape classes of a name or a body (as FileContractTests): HTML-sensitive ASCII, quote and backslash,
    /// the line and paragraph separators, a byte order mark, a soft hyphen, a letter outside ASCII.</summary>
    private static readonly char[] NameCandidates =
        ['<', '>', '&', '\'', '"', '\\', '\u2028', '\u2029', '\uFEFF', '\u00AD', '\u015F'];

    private static FileMessageSeed.Row WorstRow(Guid conversation, Guid sender)
    {
        const string Base83 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz#$%*+,-.:;=?@[]^_{|}~";
        char name = Costliest(NameCandidates);
        char type = Costliest("!#$&-^_.+abcdefghijklmnopqrstuvwxyz0123456789".ToCharArray());
        char placeholder = Costliest(Base83.ToCharArray());
        int half = (FileContract.MaxMediaTypeLength - 1) / 2;
        return new FileMessageSeed.Row(conversation, sender)
        {
            Name = new string(name, FileContract.MaxNameLength),
            MediaType = "a" + new string(type, half - 1) + "/a" + new string(type, FileContract.MaxMediaTypeLength - half - 2),
            Size = FileContract.MaxFileBytesCeiling,
            Width = FileContract.MaxImageDimension,
            Height = FileContract.MaxImageDimension,
            Placeholder = new string(placeholder, FileContract.MaxPlaceholderLength),
            HasPreview = true,
        };
    }

    /// <summary>The candidate whose run the wire's JSON encoder writes longest.</summary>
    private static char Costliest(char[] candidates) =>
        candidates.MaxBy(static c => Encoding.UTF8.GetByteCount(JsonFormatter.Default.Format(new Attachment { Name = new string(c, 10) })));

    private static string[] LongestEmojis(int count)
    {
        using Stream stream = typeof(EmojiSet).Assembly.GetManifestResourceStream(EmojiSet.ResourceName)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var all = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0 && !line.StartsWith("# ", StringComparison.Ordinal))
            {
                all.Add(line);
            }
        }

        return [.. all.OrderByDescending(static e => Encoding.UTF8.GetByteCount(e)).ThenBy(static e => e, StringComparer.Ordinal).Take(count)];
    }

    private static int Encoded(ServerFrame frame)
    {
        using PooledUtf8Payload payload = FrameCodec.FormatServerFrame(frame);
        return payload.Span.Length;
    }

    /// <summary>The message without the fields that differ between two sends (ids, times, seq).</summary>
    private static string Shape(ChatMessage message)
    {
        ChatMessage copy = message.Clone();
        copy.Id = copy.ConversationId = copy.SenderId = copy.ClientMsgId = string.Empty;
        copy.Seq = 0;
        copy.CreatedAt = null;
        foreach (Attachment attachment in copy.Attachments)
        {
            attachment.Id = string.Empty;
        }

        return JsonFormatter.Default.Format(copy);
    }

    private static AttachmentVerdict Verdict(Guid attachment, ScanStatus state, ScanDetail? detail = null) =>
        new(attachment, state, detail, null, "test-node", DateTimeOffset.UtcNow);

    private static async Task<Ack> SendAsync(RealtimeTestClient client, Guid conversation, string body, CancellationToken ct, params Guid[] attachments)
    {
        (Ack? ack, Error? error) = await SendRawAsync(client, conversation, body, attachments, ct);
        return ack ?? throw new InvalidOperationException($"The send was refused: {error}");
    }

    private static async Task<Error> SendErrorAsync(RealtimeTestClient client, Guid conversation, string body, CancellationToken ct, params Guid[] attachments)
    {
        (Ack? ack, Error? error) = await SendRawAsync(client, conversation, body, attachments, ct);
        return error ?? throw new InvalidOperationException($"The send was accepted: {ack}");
    }

    private static async Task<(Ack? Ack, Error? Error)> SendRawAsync(RealtimeTestClient client, Guid conversation, string body, Guid[] attachments, CancellationToken ct)
    {
        string rid = Guid.NewGuid().ToString("D");
        var send = new SendMessage { ConversationId = conversation.ToString("D"), ClientMsgId = Guid.NewGuid().ToString("D"), Body = body };
        send.AttachmentIds.AddRange(attachments.Select(static a => a.ToString("D")));
        await client.SendAsync(new ClientFrame { Rid = rid, SendMessage = send }, ct);
        return await AnswerAsync(client, rid, ct);
    }

    private static async Task<(Ack Ack, Error? Error)> EditAsync(RealtimeTestClient client, Guid conversation, string messageId, string body, CancellationToken ct)
    {
        string rid = Guid.NewGuid().ToString("D");
        await client.SendAsync(
            new ClientFrame { Rid = rid, EditMessage = new EditMessage { ConversationId = conversation.ToString("D"), MessageId = messageId, Body = body } },
            ct);
        (Ack? ack, Error? error) = await AnswerAsync(client, rid, ct);
        return (ack!, error);
    }

    /// <summary>The <c>Ack</c> or <c>Error</c> of <paramref name="rid"/>, skipping every other frame.</summary>
    private static async Task<(Ack? Ack, Error? Error)> AnswerAsync(RealtimeTestClient client, string rid, CancellationToken ct)
    {
        while (true)
        {
            ServerFrame frame = await client.ExpectFrameAsync(ct);
            if (frame.BodyCase == ServerFrame.BodyOneofCase.Ack && frame.Ack.Rid == rid)
            {
                return (frame.Ack, null);
            }

            if (frame.BodyCase == ServerFrame.BodyOneofCase.Error && frame.Error.Rid == rid)
            {
                return (null, frame.Error);
            }
        }
    }

    private static async Task<ServerFrame> NextAsync(RealtimeTestClient client, ServerFrame.BodyOneofCase body, CancellationToken ct)
    {
        while (true)
        {
            ServerFrame frame = await client.ExpectFrameAsync(ct);
            if (frame.BodyCase == body)
            {
                return frame;
            }
        }
    }

    private Task<Guid[]> SeedAsync(CancellationToken ct, params FileMessageSeed.Row[] rows) =>
        FileMessageSeed.InsertAsync(fixture.ConnectionString, DateTime.UtcNow, ct, rows);

    private async Task<(Guid Conversation, Guid Sender, Guid Other)> GroupAsync(string prefix, CancellationToken ct)
    {
        Guid[] users = await fixture.CreateUsersAsync(2, prefix, ct);
        GroupCreateResult created = await fixture.Resolve<IConversationWriter>().CreateGroupAsync(
            new GroupCreateRequest(users[0], Guid.NewGuid(), [users[1]], "files"), ct);
        return (created.Conversation!.Id, users[0], users[1]);
    }

    /// <summary>The job rows holding <paramref name="key"/> that satisfy <paramref name="condition"/> (a fixed SQL predicate).</summary>
    private Task<int> JobsAsync(string key, string condition, CancellationToken ct) =>
        fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM jobs WHERE dedupe_key = @k AND " + condition,
            ct,
            new SqlParameter("@k", System.Data.SqlDbType.NVarChar, 200) { Value = key });

    private async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        await using SqlConnection connection = await fixture.OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>One node of the real composition root on the fixture's database, with this package's registration.</summary>
    private sealed class Node : IAsyncDisposable
    {
        private readonly string _directory;

        private Node(WebApplication app, string directory)
        {
            App = app;
            _directory = directory;
        }

        public WebApplication App { get; }

        public Welcome? LastWelcome { get; private set; }

        public static async Task<Node> StartAsync(YankiDatabaseFixture fixture, int level, string roles)
        {
            string directory = Path.Combine(Path.GetTempPath(), "yanki-tests", "files-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var arguments = new HostStartupArguments(
                ConfigFile: null,
                Roles: roles,
                Urls: ["http://127.0.0.1:0"],
                Settings:
                [
                    $"Yanki:Database:ConnectionString={fixture.ConnectionString}",
                    "Yanki:Database:MigrateOnStartup=false",
                    "Yanki:Database:CommandTimeoutSeconds=30",
                    $"Yanki:Node:Id=files-{Guid.NewGuid().ToString("N")[..8]}",
                    "Yanki:Server:AllowInsecureHttp=true",
                    "Yanki:Server:Certificate:Source=DevCert",
                    "Yanki:Server:DrainSeconds=0",
                    "Yanki:Realtime:AllowDevTokens=false",
                    "Yanki:Logging:Console=false",
                    "Yanki:Logging:EventLog=false",
                    "Yanki:Logging:MinimumLevel=Warning",
                    $"Yanki:Logging:Directory={Path.Combine(directory, "logs")}",
                    $"Yanki:Search:IndexDirectory={Path.Combine(directory, "search")}",
                ],
                HostSettings: ["--environment", "Production"])
            {
                DataDirectory = directory,
            };

            WebApplicationBuilder builder = YankiHostFactory.CreateBuilder(arguments);
            Modules.AddModules(builder);

            // The level the test announces (Modules registers the file messages since m4-files-integration).
            FeatureLevelTestHost.UseFeatureLevel(builder.Services, level);
            builder.Services.AddHostedService<DrainHostedService>();

            WebApplication app = builder.Build();
            YankiHostFactory.ValidateStartup(app);
            YankiHostFactory.ConfigureApplication(app);
            Modules.MapModules(app);
            await app.StartAsync();
            return new Node(app, directory);
        }

        public async Task<RealtimeTestClient> ConnectAsync(Guid userId, CancellationToken ct)
        {
            IssuedSession session = await App.Services.GetRequiredService<ISessionIssuer>().IssueAsync(
                new SessionIssueRequest(userId, Yanki.Core.Domain.SessionAuthMethod.LdapBind, DeviceId: null, RemoteAddress: null, UserAgent: null), ct);
            var socket = new ClientWebSocket();
            await socket.ConnectAsync(new UriBuilder(RoleHost.ClientAddress(App)) { Scheme = "ws", Path = "/ws" }.Uri, ct);
            var client = new RealtimeTestClient(socket);
            LastWelcome = await client.HandshakeAsync(session.Token, ct);
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            await App.StopAsync(CancellationToken.None);
            await App.DisposeAsync();
            RoleHost.DeleteDataDirectory(_directory);
        }
    }
}
