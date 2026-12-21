using System.Collections.Concurrent;
using Yanki.Core.Calls;
using Yanki.Core.Media;

namespace Yanki.IntegrationTests.Media;

/// <summary>The two reads m5-livekit makes of the call store, the placement's guard as ICallStore promises it.</summary>
internal sealed class CallStoreStub : ICallStore
{
    private readonly ConcurrentDictionary<Guid, CallPlacement> _placements = new();
    private readonly Lock _gate = new();

    public IReadOnlyDictionary<string, int> Loads { get; set; } = new Dictionary<string, int>();

    public CallPlacement? Placement(Guid call) => _placements.TryGetValue(call, out CallPlacement? p) ? p : null;

    public Task<IReadOnlyDictionary<string, int>> ReadNodeLoadsAsync(CancellationToken cancellationToken) => Task.FromResult(Loads);

    public Task<CallPlacement?> SetPlacementAsync(Guid callId, string? expectedNode, CallPlacement placement, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            CallPlacement? now = Placement(callId);
            if (now?.NodeName == expectedNode)
            {
                _placements[callId] = placement;
                return Task.FromResult<CallPlacement?>(placement);
            }

            return Task.FromResult(now);
        }
    }

    public Task<CallCreateResult> CreateAsync(NewCall request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<CallSnapshot?> ReadAsync(Guid callId, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<CallApplyResult> ApplyAsync(CallSnapshot basis, CallDecision decision, DateTime now, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<LiveCallSummary>> ReadLiveCallsForUserAsync(Guid userId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<RingingCall>> ReadRingingAsync(DateTime dueBy, int max, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<IReadOnlyList<CallSnapshot>> ReadRingingPageAsync(RingingCursor? after, int max, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<LiveCallOnNode>> ReadLiveCallsOnNodeAsync(string nodeName, DateTime now, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<LiveCallRead>> ReadLiveCallsAsync(LiveCallCursor? after, int max, DateTime now, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<Guid>> ReadUncardedAsync(DateTime endedBefore, int max, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<bool> SetCardMessageAsync(Guid callId, Guid messageId, CancellationToken cancellationToken) => throw new NotSupportedException();
}

internal sealed record RecordedEvent(string Kind, MediaEventSource Source, Guid? UserId, string? MediaSessionId)
{
    public Guid CallId => Source.CallId;
}

internal sealed class RecordingMediaEvents : IMediaEvents
{
    public ConcurrentQueue<RecordedEvent> Seen { get; } = new();

    public async Task<RecordedEvent> WaitAsync(Func<RecordedEvent, bool> match)
    {
        for (int i = 0; i < 200; i++)
        {
            RecordedEvent? found = Seen.FirstOrDefault(match);
            if (found is not null)
            {
                return found;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("The event did not reach the call code.");
    }

    public Task<MediaEventOutcome> ParticipantJoinedAsync(MediaEventSource source, Guid userId, string mediaSessionId, CancellationToken cancellationToken) =>
        Record(new RecordedEvent("joined", source, userId, mediaSessionId));

    public Task<MediaEventOutcome> ParticipantLeftAsync(MediaEventSource source, Guid userId, string mediaSessionId, CancellationToken cancellationToken) =>
        Record(new RecordedEvent("left", source, userId, mediaSessionId));

    public Task<MediaEventOutcome> ParticipantAbsentAsync(MediaEventSource source, Guid userId, string? expectedMediaSessionId, CancellationToken cancellationToken) =>
        Record(new RecordedEvent("absent", source, userId, expectedMediaSessionId));

    public Task<MediaEventOutcome> RoomFinishedAsync(MediaEventSource source, CancellationToken cancellationToken) =>
        Record(new RecordedEvent("finished", source, null, null));

    private Task<MediaEventOutcome> Record(RecordedEvent recorded)
    {
        Seen.Enqueue(recorded);
        return Task.FromResult(MediaEventOutcome.Applied);
    }
}

internal sealed class InMemoryKeys : IMediaNodeKeyStore
{
    private readonly ConcurrentDictionary<string, MediaNodeKey> _keys = new(StringComparer.Ordinal);

    public void Set(string node, MediaNodeKey key) => _keys[node] = key;

    public ValueTask<MediaNodeKey?> GetAsync(string nodeName, CancellationToken cancellationToken) =>
        ValueTask.FromResult(_keys.TryGetValue(nodeName, out MediaNodeKey? key) ? key : null);

    public Task SetAsync(string nodeName, MediaNodeKey key, CancellationToken cancellationToken)
    {
        Set(nodeName, key);
        return Task.CompletedTask;
    }
}
