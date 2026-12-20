using System.Threading.Channels;
using Yanki.Protocol.V1;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Integration;

/// <summary>
/// Reads one connection without pause into an unbounded queue, so a connection that is not answering a request of its
/// own still drains the server's outbound queue (capacity 256) while many others write; requests and readers take their
/// frames from the queue. One reader of the queue at a time.
/// </summary>
internal sealed class FramePump : IAsyncDisposable
{
    private readonly RealtimeTestClient _client;
    private readonly Channel<ServerFrame> _frames = Channel.CreateUnbounded<ServerFrame>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private int _resyncs;

    public FramePump(RealtimeTestClient client)
    {
        _client = client;
        _loop = Task.Run(ReadAsync);
    }

    /// <summary>
    /// How many <c>ResyncRequired</c> frames the connection has received so far, whoever reads the queue: a test learns
    /// whose outbound queue overflowed, the server's counter says only how often.
    /// </summary>
    public int ResyncsReceived => Volatile.Read(ref _resyncs);

    /// <summary>The next frame the connection received.</summary>
    public ValueTask<ServerFrame> NextAsync(CancellationToken cancellationToken) => _frames.Reader.ReadAsync(cancellationToken);

    /// <summary>Sends <paramref name="frame"/> as it is.</summary>
    public Task SendAsync(ClientFrame frame, CancellationToken cancellationToken) => _client.SendAsync(frame, cancellationToken);

    /// <summary>
    /// Sends <paramref name="frame"/> under a fresh rid and returns the <c>Ack</c> or <c>Error</c> that answers it, skipping
    /// every other frame on the way; or the <c>ResyncRequired{full: true}</c> that came first. The server empties a
    /// connection's whole outbound queue when it overflows and nothing of one conversation can be dropped instead, answers
    /// included, and never sends a dropped answer again (docs/protocol.md "Sınırlar ve hız (T7)", the outbound queue's
    /// overflow): the request then ends without its answer and the client sends it again, as after its response timeout
    /// ("İstek/yanıt korelasyonu"). The full resync is that condition itself, so the caller decides at once instead of
    /// waiting for the timeout. An answer that was queued after the drain may still come; its rid is then no longer
    /// waited for.
    /// </summary>
    public async Task<ServerFrame> RequestAsync(ClientFrame frame, CancellationToken cancellationToken)
    {
        string rid = Guid.NewGuid().ToString("D");
        frame.Rid = rid;
        await _client.SendAsync(frame, cancellationToken);
        while (true)
        {
            ServerFrame answer = await NextAsync(cancellationToken);
            if ((answer.BodyCase == ServerFrame.BodyOneofCase.Ack && answer.Ack.Rid == rid)
                || (answer.BodyCase == ServerFrame.BodyOneofCase.Error && answer.Error.Rid == rid)
                || (answer.BodyCase == ServerFrame.BodyOneofCase.ResyncRequired && answer.ResyncRequired.Full))
            {
                return answer;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
            // The loop ends by cancellation.
        }

        await _client.DisposeAsync();
        _stop.Dispose();
    }

    private async Task ReadAsync()
    {
        try
        {
            while (true)
            {
                ServerFrame frame = await _client.ExpectFrameAsync(_stop.Token);
                if (frame.BodyCase == ServerFrame.BodyOneofCase.ResyncRequired)
                {
                    Interlocked.Increment(ref _resyncs);
                }

                await _frames.Writer.WriteAsync(frame, _stop.Token);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !_stop.IsCancellationRequested)
        {
            // A reader waiting for a frame sees why the connection stopped.
            _frames.Writer.TryComplete(exception);
        }
        finally
        {
            _frames.Writer.TryComplete();
        }
    }
}
