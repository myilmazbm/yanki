using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Ids;
using Yanki.Core.Media;
using Yanki.Data;
using Yanki.Data.Calls;
using Yanki.IntegrationTests.Data;
using Yanki.Media;
using Yanki.Media.Nodes;
using Yanki.Media.Rooms;
using Yanki.Server.CallJobs;
using Yanki.Testing.Media;

namespace Yanki.IntegrationTests.Calls;

/// <summary>Records every chat event a card publishes.</summary>
internal sealed class RecordingChatEvents : IChatEventSink
{
    public ConcurrentQueue<ChatEvent> Published { get; } = new();

    /// <summary>Told of every event as it is published.</summary>
    public Action<ChatEvent>? OnPublished { get; set; }

    public ValueTask PublishAsync(ChatEvent chatEvent, CancellationToken cancellationToken)
    {
        Published.Enqueue(chatEvent);
        OnPublished?.Invoke(chatEvent);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// M5 (m5-calls-jobs): the call module and the call jobs over the class's database and fake clock, with recorded hints
/// and chat events, and either the small media stand-in or the media module itself over the fake LiveKit (two nodes,
/// <c>media-a</c> and <c>media-b</c>, on the same fake clock). Nothing listens; nothing starts by itself.
/// </summary>
internal sealed class CallJobsKit : IAsyncDisposable
{
    public static readonly MediaNodeKey KeyA = new("APIjobsA", "secret-of-jobs-node-a-0123456789abcdef01234");
    public static readonly MediaNodeKey KeyB = new("APIjobsB", "secret-of-jobs-node-b-0123456789abcdef01234");

    private readonly ServiceProvider _services;
    private readonly ServiceProvider? _media;

    /// <param name="fixture">The class's database.</param>
    /// <param name="liveKit">The media module over the fake LiveKit instead of the stand-in.</param>
    /// <param name="mediaNodes">False: <c>Yanki:Media:Nodes</c> is empty (calls off; the chains rest, <see cref="CallJobsGate"/>).</param>
    /// <param name="lifetime">The host's lifetime as the call module sees it (none by default, as in a host that has none).</param>
    public CallJobsKit(YankiDatabaseFixture fixture, bool liveKit = false, bool mediaNodes = true, IHostApplicationLifetime? lifetime = null)
    {
        Fixture = fixture;
        MediaNodeOptions[] nodes = !mediaNodes ? [] : liveKit
            ?
            [
                new MediaNodeOptions { Name = "media-a", Url = "http://media-a.livekit.test:7880/" },
                new MediaNodeOptions { Name = "media-b", Url = "http://media-b.livekit.test:7880/" },
            ]
            : [new MediaNodeOptions { Name = "media-1", Url = "http://127.0.0.1:1/" }];
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        services.AddMetrics();
        services.AddSingleton<TimeProvider>(fixture.Clock);
        services.AddSingleton(fixture.Resolve<SqlConnectionSource>());
        services.AddSingleton(fixture.Resolve<IJobQueue>());
        services.AddSingleton(UuidV7.Shared);
        services.AddSingleton<ICallHints>(Hints);
        services.AddSingleton<IChatEventSink>(Events);
        if (lifetime is not null)
        {
            services.AddSingleton(lifetime);
        }

        services.AddOptions<MediaOptions>().Configure(o => o.Nodes = nodes);
        CallDataRegistration.Register(services);
        if (liveKit)
        {
            // The media module on the system clock (its retries and time-outs wait on it; the fake clock never moves by
            // itself), the call side on the fixture's: the two meet only through the media seam, as in the product.
            LiveKit = new FakeLiveKit(TimeProvider.System);
            A = LiveKit.AddNode("media-a", KeyA);
            B = LiveKit.AddNode("media-b", KeyB);
            var keys = new Media.InMemoryKeys();
            keys.Set(A.Name, KeyA);
            keys.Set(B.Name, KeyB);
            var media = new ServiceCollection();
            media.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
            media.AddMetrics();
            media.AddSingleton(TimeProvider.System);
            media.AddOptions<ServerOptions>().Configure(static o => o.PublicUrl = "https://yanki.corp.example");
            media.AddOptions<MediaOptions>().Configure(o => o.Nodes = nodes);
            media.AddSingleton(LiveKit.Transport());
            media.AddSingleton<IMediaNodeKeyStore>(keys);
            media.AddSingleton<ICallStore>(_ => _services!.GetRequiredService<ICallStore>());
            media.AddSingleton<IMediaEvents>(_ => _services!.GetRequiredService<IMediaEvents>());
            media.AddYankiMedia();
            _media = media.BuildServiceProvider();
            services.AddSingleton<IMediaRooms>(_ => _media.GetRequiredService<IMediaRooms>());
            services.AddSingleton<MediaPlacements>(_ => _media.GetRequiredService<MediaPlacements>());
        }
        else
        {
            services.AddSingleton<IMediaRooms>(StandIn);
        }

        services.AddYankiCallJobs();
        _services = services.BuildServiceProvider();
    }

    public YankiDatabaseFixture Fixture { get; }

    public StandInMediaRooms StandIn { get; } = new();

    public FakeLiveKit? LiveKit { get; }

    public FakeLiveKitNode? A { get; }

    public FakeLiveKitNode? B { get; }

    public RecordingCallHints Hints { get; } = new();

    public RecordingChatEvents Events { get; } = new();

    public ICallStore Store => _services.GetRequiredService<ICallStore>();

    public CallTransitions Transitions => _services.GetRequiredService<CallTransitions>();

    public IMediaRooms Rooms => _services.GetRequiredService<IMediaRooms>();

    public MediaPlacements Placements => _services.GetRequiredService<MediaPlacements>();

    public CallCards Cards => _services.GetRequiredService<CallCards>();

    public CallRingPass Ring => _services.GetRequiredService<CallRingPass>();

    public CallReconcilePass Reconcile => _services.GetRequiredService<CallReconcilePass>();

    public T Get<T>()
        where T : notnull => _services.GetRequiredService<T>();

    /// <summary>Probes the fake nodes (the registry's health), <paramref name="times"/> in a row.</summary>
    public async Task ProbeAsync(int times = 1)
    {
        var prober = new MediaNodeProber(_media!.GetRequiredService<MediaNodeRegistry>(), _media!.GetRequiredService<Yanki.Media.LiveKit.LiveKitRoomService>());
        for (int i = 0; i < times; i++)
        {
            await prober.ProbeAllAsync(CancellationToken.None);
        }
    }

    /// <summary>A conversation (DM for two people, a group otherwise) whose members are new users, each with a live session.</summary>
    public async Task<(Guid Conversation, Guid[] People, Guid[] Sessions)> ConversationAsync(int count, CancellationToken ct)
    {
        Guid[] people = await Fixture.CreateUsersAsync(count, "jobs-" + Guid.NewGuid().ToString("N")[..6] + "-", ct);
        Guid conversation = await Fixture.CreateConversationAsync(ct);
        var sessions = new Guid[count];
        for (int i = 0; i < count; i++)
        {
            await ExecAsync(
                """
                INSERT INTO dbo.conversation_members (conversation_id, user_id, role, last_read_seq, visible_from_seq, mention_count, muted, notify_level, joined_at)
                VALUES (@c, @u, 0, 0, 1, 0, 0, 0, SYSUTCDATETIME());
                UPDATE dbo.conversations SET member_count = (SELECT COUNT(*) FROM dbo.conversation_members WHERE conversation_id = @c) WHERE id = @c;
                """,
                ct,
                ("@c", conversation),
                ("@u", people[i]));
            sessions[i] = await SessionAsync(people[i], ct);
        }

        return (conversation, people, sessions);
    }

    /// <summary>A live session of <paramref name="user"/> (a seat's session must live, or the reconciliation takes the seat out, P1).</summary>
    public async Task<Guid> SessionAsync(Guid user, CancellationToken ct)
    {
        Guid id = Guid.NewGuid();
        DateTime now = Transitions.Now();
        await ExecAsync(
            """
            INSERT INTO dbo.sessions (id, user_id, token_hash, issued_at, expires_at, last_seen_at, auth_method)
            VALUES (@id, @u, @hash, @now, DATEADD(day, 1, @now), @now, 0);
            """,
            ct,
            ("@id", id),
            ("@u", user),
            ("@hash", Guid.NewGuid().ToString("N")),
            ("@now", now));
        return id;
    }

    /// <summary>
    /// A ringing call started by <paramref name="people"/>[0] with session <paramref name="sessions"/>[0], ringing the
    /// others, and placed (on the stand-in's node, or by the media module on a fake node).
    /// </summary>
    public async Task<CallSnapshot> RingAsync(Guid conversation, CallKind kind, Guid[] people, Guid[] sessions, CancellationToken ct, bool place = true)
    {
        DateTime now = Transitions.Now();
        CallCreateResult created = await Store.CreateAsync(
            new NewCall(kind, conversation, people[0], Guid.NewGuid(), sessions[0], now.AddSeconds(30), false, null, null, people[1..], now),
            ct);
        Assert.Equal(CallCreateKind.Created, created.Kind);
        return place ? await PlaceAsync(created.Call, ct) : created.Call;
    }

    /// <summary>A meeting of the conversation started by <paramref name="host"/>.</summary>
    public async Task<CallSnapshot> MeetingAsync(Guid conversation, Guid host, Guid session, CancellationToken ct)
    {
        DateTime now = Transitions.Now();
        CallCreateResult created = await Store.CreateAsync(
            new NewCall(CallKind.Meeting, conversation, host, Guid.NewGuid(), session, null, false, null, null, [], now), ct);
        return await PlaceAsync(created.Call, ct);
    }

    /// <summary>Places the call's room and returns the call as stored.</summary>
    public async Task<CallSnapshot> PlaceAsync(CallSnapshot call, CancellationToken ct)
    {
        if (LiveKit is null)
        {
            await Store.SetPlacementAsync(call.CallId, null, new CallPlacement("media-1", StandInMediaRooms.RoomId("media-1", call.CallId)), ct);
        }
        else
        {
            MediaPlacementResult placed = await Placements.PlaceAsync(call.CallId, null, ct);
            Assert.Equal(MediaPlacementOutcome.Placed, placed.Outcome);
        }

        return (await Store.ReadAsync(call.CallId, ct))!;
    }

    /// <summary>Runs an event for a person (their right proven by the write) and returns the call after it.</summary>
    public async Task<CallTransitionResult> ActAsync(CallSnapshot call, Guid actor, CallEvent callEvent, CancellationToken ct) =>
        await Transitions.RunAsync((await Store.ReadAsync(call.CallId, ct))!, _ => callEvent, actor, null, ct);

    /// <summary>The messages of a conversation as (seq, kind, sender, metadata, body, client_msg_id).</summary>
    public async Task<List<(long Seq, byte Kind, Guid Sender, string? Metadata, string? Body, Guid Key)>> MessagesAsync(Guid conversation, CancellationToken ct)
    {
        var rows = new List<(long, byte, Guid, string?, string?, Guid)>();
        await using SqlConnection connection = await Fixture.OpenAsync(ct);
        await using var command = new SqlCommand(
            "SELECT seq, kind, sender_id, metadata, body, client_msg_id FROM dbo.messages WHERE conversation_id = @c ORDER BY seq;", connection);
        command.Parameters.AddWithValue("@c", conversation);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            string? metadata = await reader.IsDBNullAsync(3, ct) ? null : reader.GetString(3);
            string? body = await reader.IsDBNullAsync(4, ct) ? null : reader.GetString(4);
            rows.Add((reader.GetInt64(0), reader.GetByte(1), reader.GetGuid(2), metadata, body, reader.GetGuid(5)));
        }

        return rows;
    }

    /// <summary>Every member's (user, last_read_seq, mention_count) and the conversation's last_seq.</summary>
    public async Task<(long LastSeq, Dictionary<Guid, (long Read, int Mentions)> Members)> CursorsAsync(Guid conversation, CancellationToken ct)
    {
        var members = new Dictionary<Guid, (long, int)>();
        await using SqlConnection connection = await Fixture.OpenAsync(ct);
        await using var command = new SqlCommand(
            """
            SELECT last_seq FROM dbo.conversations WHERE id = @c;
            SELECT user_id, last_read_seq, mention_count FROM dbo.conversation_members WHERE conversation_id = @c;
            """,
            connection);
        command.Parameters.AddWithValue("@c", conversation);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        long last = reader.GetInt64(0);
        await reader.NextResultAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            members[reader.GetGuid(0)] = (reader.GetInt64(1), reader.GetInt32(2));
        }

        return (last, members);
    }

    public async Task ExecAsync(string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        await using SqlConnection connection = await Fixture.OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection);
        foreach ((string name, object value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        if (_media is not null)
        {
            await _media.DisposeAsync();
        }

        LiveKit?.Dispose();
    }
}
