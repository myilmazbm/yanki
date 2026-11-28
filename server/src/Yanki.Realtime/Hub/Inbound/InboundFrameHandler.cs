using Microsoft.Extensions.Options;
using Yanki.Core.Hosting;
using Yanki.Protocol.V1;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Protocol;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// The inbound pipeline (m2-hub-inbound fills it). Wave-0 skeleton: the v1 behaviour of the read loop,
/// moved behind <see cref="IInboundFrameHandler"/> unchanged: no handshake limit, <c>Welcome</c> without
/// limits and without resume, every M2 body answered as unknown. It does not call
/// <see cref="IHubDelivery.ActivateLive"/> yet because wave 0 registers no delivery; m2-hub-inbound adds
/// that call right after <c>Welcome</c> is queued (see <see cref="IInboundFrameHandler.OnAuthenticatedAsync"/>).
/// </summary>
internal sealed class InboundFrameHandler(
    IOptions<RealtimeOptions> options,
    INodeInfo nodeInfo,
    TimeProvider timeProvider) : IInboundFrameHandler
{
    private readonly RealtimeOptions _options = options.Value;

    public ValueTask<IDisposable> EnterHandshakeAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult<IDisposable>(NoSlot.Instance);

    public ValueTask OnAuthenticatedAsync(IRealtimeConnection connection, Hello hello, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Guid userId = connection.UserId ?? throw new InvalidOperationException("OnAuthenticatedAsync needs an authenticated connection.");

        connection.Enqueue(ServerFrames.Welcome(
            sessionId: connection.ConnectionId,
            userId: userId,
            nodeId: nodeInfo.NodeId,
            serverTime: timeProvider.GetUtcNow(),
            heartbeatIntervalMs: _options.HeartbeatIntervalMs,
            serverVersion: nodeInfo.Version));
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> HandleAsync(IRealtimeConnection connection, ClientFrame frame, CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);

    public void OnClosed(IRealtimeConnection connection)
    {
    }

    private sealed class NoSlot : IDisposable
    {
        public static readonly NoSlot Instance = new();

        public void Dispose()
        {
        }
    }
}
