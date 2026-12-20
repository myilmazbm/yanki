using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Core.Media;
using Yanki.Data;
using Yanki.Data.Calls;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// M5 (m5-calls): a small stand-in for the media side behind <see cref="IMediaRooms"/> (m5-livekit builds the real fake
/// LiveKit; this one only places rooms, hands out opaque tokens and records what it was asked). Placing succeeds on the
/// healthy nodes, or fails on demand.
/// </summary>
internal sealed class StandInMediaRooms : IMediaRooms
{
    private readonly ConcurrentDictionary<string, bool> _healthy = new(StringComparer.Ordinal);

    public StandInMediaRooms(params string[] nodes)
    {
        foreach (string node in nodes.Length == 0 ? ["media-1"] : nodes)
        {
            _healthy[node] = true;
        }
    }

    /// <summary>When true, placing a room finds no node.</summary>
    public bool FailPlacement { get; set; }

    /// <summary>When true, placing a room throws as a node that does not answer.</summary>
    public bool ThrowOnPlacement { get; set; }

    public ConcurrentQueue<string> Calls { get; } = new();

    public IReadOnlyList<MediaNodeHealth> Health =>
        [.. _healthy.OrderBy(static p => p.Key, StringComparer.Ordinal).Select(static p => new MediaNodeHealth(p.Key, p.Value, DateTimeOffset.UtcNow))];

    public void SetHealthy(string node, bool healthy) => _healthy[node] = healthy;

    public Task<MediaRoomRef?> CreateRoomAsync(Guid callId, string? avoidNode, CancellationToken cancellationToken)
    {
        Calls.Enqueue("create " + callId.ToString("N"));
        if (ThrowOnPlacement)
        {
            throw new MediaNodeUnavailableException("The stand-in's nodes do not answer.");
        }

        string? node = FailPlacement
            ? null
            : _healthy.Where(p => p.Value && p.Key != avoidNode).Select(static p => p.Key).Order(StringComparer.Ordinal).FirstOrDefault()
              ?? _healthy.Where(static p => p.Value).Select(static p => p.Key).Order(StringComparer.Ordinal).FirstOrDefault();
        return Task.FromResult(node is null ? null : new MediaRoomRef(node, RoomId(node, callId), callId));
    }

    public ValueTask<MediaSeat> IssueSeatAsync(MediaRoomRef room, Guid userId, MediaGrants grants, CancellationToken cancellationToken)
    {
        Calls.Enqueue("seat " + room.NodeName);
        return ValueTask.FromResult(new MediaSeat($"wss://yanki.corp.example/media/{room.NodeName}/rtc", "token-" + Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.AddMinutes(2)));
    }

    public Task MuteMicrophoneAsync(MediaRoomRef room, Guid userId, CancellationToken cancellationToken) => Record("mute");

    public Task SetCanPublishAsync(MediaRoomRef room, Guid userId, bool canPublish, CancellationToken cancellationToken) => Record("publish");

    public Task SetRoleSignalAsync(MediaRoomRef room, Guid userId, CallParticipantRole role, long version, CancellationToken cancellationToken) => Record("role " + MediaNames.RoleSignal(role, version));

    public Task RemoveParticipantAsync(MediaRoomRef room, Guid userId, CancellationToken cancellationToken) => Record("remove " + room.NodeName);

    public Task DisconnectParticipantAsync(MediaRoomRef room, Guid userId, CancellationToken cancellationToken) => Record("disconnect " + room.NodeName);

    public async Task DeleteRoomAsync(MediaRoomRef room, CancellationToken cancellationToken)
    {
        await Record("delete " + room.NodeName);
        if (OnDeleteRoom is { } hook)
        {
            await hook(cancellationToken);
        }
    }

    /// <summary>When set, a room deletion runs it after recording (a media node that answers slowly).</summary>
    public Func<CancellationToken, Task>? OnDeleteRoom { get; set; }

    /// <summary>When set, a listing waits until its request is cancelled (a node that passes the probe but answers slowly), and this completes when one began.</summary>
    public TaskCompletionSource? HangListing { get; set; }

    public async Task<IReadOnlyList<MediaRoomListing>> ListRoomsAsync(string nodeName, CancellationToken cancellationToken)
    {
        if (HangListing is { } hang)
        {
            hang.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        return [];
    }

    /// <summary>The stand-in keeps no rooms: every placed room is there, with the id it gave (P29's query finds nothing to repair).</summary>
    public Task<string?> RoomIdAsync(string nodeName, Guid callId, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(RoomId(nodeName, callId));

    /// <summary>The room id this stand-in gives a call on a node.</summary>
    public static string RoomId(string node, Guid callId) => "RM_" + node + "_" + callId.ToString("N")[..12];

    private Task Record(string what)
    {
        Calls.Enqueue(what);
        return Task.CompletedTask;
    }
}

/// <summary>Records every hint the call code publishes.</summary>
internal sealed class RecordingCallHints : ICallHints
{
    public ConcurrentQueue<(CallSnapshot Call, IReadOnlyList<CallSeatChange> Changes)> Published { get; } = new();

    public ConcurrentQueue<CallSnapshot> Announced { get; } = new();

    public ValueTask PublishAsync(CallSnapshot snapshot, IReadOnlyList<CallSeatChange> changes, CancellationToken cancellationToken)
    {
        Published.Enqueue((snapshot, changes));
        return ValueTask.CompletedTask;
    }

    /// <summary>m5-calls-jobs: the announcement of this call fails (a broadcast that failed).</summary>
    public Guid? FailAnnounceFor { get; set; }

    public ValueTask AnnounceAsync(CallSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (snapshot.CallId == FailAnnounceFor)
        {
            throw new InvalidOperationException("The announcement failed (test).");
        }

        Announced.Enqueue(snapshot);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Records the calls the card's observer is told of.</summary>
internal sealed class RecordingEndedObserver : ICallEndedObserver
{
    public ConcurrentQueue<CallSnapshot> Told { get; } = new();

    public ValueTask CallEndedAsync(CallSnapshot snapshot, CancellationToken cancellationToken)
    {
        Told.Enqueue(snapshot);
        return ValueTask.CompletedTask;
    }
}

/// <summary>The call store and runner on the class's database, with the stand-in media side and recorded hints.</summary>
internal sealed class CallTestKit
{
    public CallTestKit(YankiDatabaseFixture fixture, StandInMediaRooms? rooms = null)
    {
        Fixture = fixture;
        Rooms = rooms ?? new StandInMediaRooms();
        Store = new SqlCallStore(fixture.Resolve<SqlConnectionSource>(), fixture.Clock);
        ServiceProvider services = new ServiceCollection()
            .AddSingleton<IMediaRooms>(Rooms)
            .AddSingleton<ICallEndedObserver>(Ended)
            .BuildServiceProvider();
        Transitions = new CallTransitions(Store, Store, Hints, Options.Create(new MediaOptions()), services, fixture.Clock, NullLogger<CallTransitions>.Instance);
        Events = new CallMediaEvents(Transitions, Store, new SqlMeetingStore(fixture.Resolve<SqlConnectionSource>()), NullLogger<CallMediaEvents>.Instance);
    }

    public YankiDatabaseFixture Fixture { get; }

    public StandInMediaRooms Rooms { get; }

    public SqlCallStore Store { get; }

    public RecordingCallHints Hints { get; } = new();

    /// <summary>The calls the card's observer was told of.</summary>
    public RecordingEndedObserver Ended { get; } = new();

    public CallTransitions Transitions { get; }

    public CallMediaEvents Events { get; }

    /// <summary>A group conversation with <paramref name="count"/> new members; returns it and the members.</summary>
    public async Task<(Guid Conversation, Guid[] Members)> GroupAsync(int count, CancellationToken cancellationToken)
    {
        Guid[] users = await Fixture.CreateUsersAsync(count, "call-" + Guid.NewGuid().ToString("N")[..6] + "-", cancellationToken);
        Guid conversation = await Fixture.CreateConversationAsync(cancellationToken);
        foreach (Guid user in users)
        {
            await AddMemberAsync(conversation, user, cancellationToken);
        }

        return (conversation, users);
    }

    public async Task AddMemberAsync(Guid conversation, Guid user, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await Fixture.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.conversation_members (conversation_id, user_id, role, last_read_seq, visible_from_seq, mention_count, muted, notify_level, joined_at)
            VALUES (@c, @u, 0, 0, 1, 0, 0, 0, SYSUTCDATETIME());
            UPDATE dbo.conversations SET member_count = (SELECT COUNT(*) FROM dbo.conversation_members WHERE conversation_id = @c) WHERE id = @c;
            """,
            connection);
        command.Parameters.AddWithValue("@c", conversation);
        command.Parameters.AddWithValue("@u", user);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RemoveMemberAsync(Guid conversation, Guid user, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await Fixture.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("DELETE FROM dbo.conversation_members WHERE conversation_id = @c AND user_id = @u;", connection);
        command.Parameters.AddWithValue("@c", conversation);
        command.Parameters.AddWithValue("@u", user);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>A ringing call by <paramref name="caller"/> to <paramref name="rung"/>, created and placed as a start would (P20).</summary>
    public async Task<CallSnapshot> RingAsync(Guid conversation, CallKind kind, Guid caller, IReadOnlyList<Guid> rung, CancellationToken cancellationToken)
    {
        DateTime now = Transitions.Now();
        CallCreateResult created = await Store.CreateAsync(
            new NewCall(kind, conversation, caller, Guid.NewGuid(), Guid.NewGuid(), now.AddSeconds(30), false, null, null, rung, now),
            cancellationToken);
        Assert.Equal(CallCreateKind.Created, created.Kind);
        var placement = new CallPlacement("media-1", StandInMediaRooms.RoomId("media-1", created.Call.CallId));
        Assert.NotNull(await Store.SetPlacementAsync(created.Call.CallId, null, placement, cancellationToken));
        return created.Call with { MediaNode = placement.NodeName, MediaRoomId = placement.RoomId };
    }
}
