using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Yanki.WsLoad;

/// <summary>
/// One frame to write: the payload, the send's intended time (0: not a scheduled send), its stream, and for rev fan-out
/// and chat sends the cell set to the moment the frame is taken for writing.
/// </summary>
internal readonly record struct Outgoing(byte[] Payload, long Intended, StreamKind? Stream, StrongBox<long>? Written = null);

/// <summary>
/// The frames of one connection, written one at a time and in order. A scheduled send is written by its caller (the
/// pacer thread) when nothing of this connection is queued or being written (<see cref="Post"/>); every other frame, and
/// a send that finds the connection busy, goes through the queue and its write loop (<see cref="RunAsync"/>).
/// </summary>
/// <remarks>
/// Why the caller writes (m3-wave3): through the queue, a send is written by a thread-pool continuation of the write loop.
/// In the reconnect wave the generator's thread pool is full of the reconnects' own work (the queue reached 475 items)
/// and the sends of the wave's first seconds left 30-80 ms after their intended time, which the judged ack (measured from
/// the intended moment) counted as the server's. The pacer thread runs above normal priority and the socket write of a
/// small frame on an idle connection completes without waiting, so the frame leaves at its intended time. What a send is
/// and when it is intended do not change; the lag is measured at the same point (the moment the frame is taken).
/// </remarks>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The gate's wait handle is never created (only Wait(0), WaitAsync and Release), so disposing it frees nothing; the pacer may still call Post after the connection ended.")]
internal sealed class Outbox
{
    private readonly Channel<Outgoing> _queue = Channel.CreateUnbounded<Outgoing>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> _write;
    private readonly Action<Outgoing> _taken;
    private readonly CancellationToken _token;

    // Frames written to the queue and not yet taken from it by the write loop.
    private int _queued;

    /// <param name="write">Writes one text frame (the socket's send).</param>
    /// <param name="taken">Called with every frame at the moment it is taken for writing (lag and write mark).</param>
    /// <param name="token">The connection's token.</param>
    public Outbox(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write, Action<Outgoing> taken, CancellationToken token)
    {
        _write = write;
        _taken = taken;
        _token = token;
    }

    /// <summary>Frames sent inline by <see cref="Post"/> (tests).</summary>
    public long InlineWrites { get; private set; }

    /// <summary>Nothing queued and nothing being written (tests).</summary>
    public bool Idle => Volatile.Read(ref _queued) == 0 && _gate.CurrentCount == 1;

    /// <summary>Queues a frame for the write loop; false once the outbox is completed.</summary>
    public bool Enqueue(Outgoing item)
    {
        Interlocked.Increment(ref _queued);
        if (_queue.Writer.TryWrite(item))
        {
            return true;
        }

        Interlocked.Decrement(ref _queued);
        return false;
    }

    /// <summary>
    /// A scheduled send: written by the caller when the connection is idle (nothing queued, nothing being written),
    /// otherwise queued behind what is there. Never waits.
    /// </summary>
    public bool Post(Outgoing item)
    {
        if (Volatile.Read(ref _queued) == 0 && _gate.Wait(0))
        {
            // Only the gate's holder takes from the queue: empty now means nothing of this connection is ahead.
            if (Volatile.Read(ref _queued) == 0)
            {
                WriteInline(item);
                return true;
            }

            _gate.Release();
        }

        return Enqueue(item);
    }

    /// <summary>No more frames; the write loop ends once the queue is empty.</summary>
    public void Complete() => _queue.Writer.TryComplete();

    /// <summary>The write loop: takes the gate for each run of queued frames, so an inline write and a queued one never overlap.</summary>
    public async Task RunAsync()
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync(_token))
            {
                await _gate.WaitAsync(_token);
                try
                {
                    while (_queue.Reader.TryRead(out Outgoing item))
                    {
                        Interlocked.Decrement(ref _queued);
                        _taken(item);
                        await _write(item.Payload, _token);
                    }
                }
                finally
                {
                    _gate.Release();
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            // Connection gone; the receive loop reports the close.
        }
    }

    // Runs on the pacer thread, which must not end: every exception stops at this connection (the gate is released on
    // every path but a write still in flight, whose own continuation releases it), as a fault of the write loop used to
    // stop at its task.
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "An unexpected fault of one connection's write must not end the pacer thread and with it the run; the receive loop reports a broken connection.")]
    private void WriteInline(Outgoing item)
    {
        bool release = true;
        try
        {
            _taken(item);
            InlineWrites++;
            ValueTask write = _write(item.Payload, _token);
            if (!write.IsCompleted)
            {
                release = false;
                _ = FinishAsync(write);
                return;
            }

            write.GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // Connection gone (or an unexpected fault of this connection only); the receive loop reports the close.
        }
        finally
        {
            if (release)
            {
                _gate.Release();
            }
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Nothing awaits this task; the gate must be released whatever the write ended with.")]
    private async Task FinishAsync(ValueTask write)
    {
        try
        {
            await write;
        }
        catch (Exception)
        {
            // Connection gone.
        }
        finally
        {
            _gate.Release();
        }
    }
}
