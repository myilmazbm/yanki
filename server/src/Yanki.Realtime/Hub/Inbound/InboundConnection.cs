using System.Threading.Channels;
using Yanki.Core.Sessions;
using Yanki.Protocol.V1;
using Yanki.Realtime.Contracts;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>A request waiting in a connection's queue, with the time it was read off the socket.</summary>
internal readonly record struct InboundRequest(ClientFrame Frame, long ReceivedTimestamp);

/// <summary>
/// The inbound pipeline's state of one authenticated connection: the strictly ordered request queue
/// (T7) and its single worker, the typing limiter, the user's budgets and the running replay.
/// </summary>
internal sealed class InboundConnection : IDisposable
{
    private readonly CancellationTokenSource _closed = new();
    private int _released;

    public InboundConnection(IRealtimeConnection connection, SessionPrincipal principal, UserBudgets budgets, int queueCapacity)
    {
        Connection = connection;
        Principal = principal;
        Budgets = budgets;
        Requests = Channel.CreateBounded<InboundRequest>(new BoundedChannelOptions(queueCapacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    public IRealtimeConnection Connection { get; }

    public SessionPrincipal Principal { get; }

    public Guid UserId => Principal.UserId;

    public UserBudgets Budgets { get; }

    /// <summary>Requests that expect a reply, in arrival order. The read loop writes, the worker reads.</summary>
    public Channel<InboundRequest> Requests { get; }

    /// <summary>The worker draining <see cref="Requests"/>; started by the first request.</summary>
    public Task? Worker { get; set; }

    /// <summary>The replay of the Hello, when one runs.</summary>
    public Task? Replay { get; set; }

    /// <summary><see cref="TimeProvider"/> timestamp of the last accepted <c>Typing</c>; touched by the read loop only.</summary>
    public long LastTypingTimestamp { get; set; } = long.MinValue;

    /// <summary>Cancelled when the read loop ended.</summary>
    public CancellationToken Closed => _closed.Token;

    /// <summary>Ends the worker and the replay; true for the first caller only.</summary>
    public bool TryRelease()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return false;
        }

        Requests.Writer.TryComplete();
        _closed.Cancel();
        return true;
    }

    /// <summary>Disposes once the worker and the replay have ended (they observe <see cref="Closed"/>).</summary>
    public void DisposeWhenIdle()
    {
        Task worker = Worker ?? Task.CompletedTask;
        Task replay = Replay ?? Task.CompletedTask;
        if (worker.IsCompleted && replay.IsCompleted)
        {
            Dispose();
            return;
        }

        _ = Task.WhenAll(worker, replay).ContinueWith(
            static (_, state) => ((InboundConnection)state!).Dispose(),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public void Dispose() => _closed.Dispose();
}
