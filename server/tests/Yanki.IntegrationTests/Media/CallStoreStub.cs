using System.Collections.Concurrent;
using Yanki.Core.Calls;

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

    public Task<IReadOnlyList<RingingCall>> ReadRingingAsync(int max, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<IReadOnlyList<LiveCallOnNode>> ReadLiveCallsOnNodeAsync(string nodeName, DateTime now, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<LiveCallRead>> ReadLiveCallsAsync(LiveCallCursor? after, int max, DateTime now, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<Guid>> ReadUncardedAsync(DateTime endedBefore, int max, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<bool> SetCardMessageAsync(Guid callId, Guid messageId, CancellationToken cancellationToken) => throw new NotSupportedException();
}
