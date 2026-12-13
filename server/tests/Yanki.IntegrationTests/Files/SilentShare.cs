using Yanki.Core.Files;
using Yanki.Files;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// A file server that goes silent, at the store's own file system calls (<see cref="ShareBlobStore.Hook"/>): from
/// <see cref="Begin"/> to <see cref="End"/> every synchronous call blocks the thread that makes it in a kernel wait, as an
/// SMB call on a silent server does, and every read or write on an open handle stays pending without a thread, as
/// overlapped I/O does; neither honours a cancellation. With <c>blockIo: true</c> (m4-share-writes: the door forced open)
/// a read or write blocks the thread that issues it as well, in the same kernel wait, before it returns: what a write that
/// extends its file does when Windows completes it synchronously. At <see cref="End"/> the calls that waited fail with
/// the network error SMB gives when it stops waiting (<c>ERROR_NETNAME_DELETED</c>), or, with <c>answer: true</c>, go
/// through late as on a server that answers again; later calls go through. Counts what it held: the threads blocked at
/// once, and how many of them were thread-pool threads.
/// </summary>
internal sealed class SilentShare : ShareCallHook, IDisposable
{
    private const int ErrorNetNameDeleted = unchecked((int)0x80070040);

    private readonly Lock _gate = new();
    private readonly List<ManualResetEvent> _events = [];
    private ManualResetEvent? _silence;
    private TaskCompletionSource<bool>? _ioSilence;
    private bool _blockIo;
    private bool _answer;
    private int _blocked;
    private int _maxBlocked;
    private int _poolThreadsBlocked;
    private int _entered;
    private int _pending;
    private int _writersOpened;
    private int _ioBlocked;

    /// <summary>Threads blocked in a file system call right now.</summary>
    public int Blocked => Volatile.Read(ref _blocked);

    /// <summary>The most threads blocked at once since the store was created.</summary>
    public int MaxBlocked => Volatile.Read(ref _maxBlocked);

    /// <summary>Of the blocked calls, those made on a thread-pool thread.</summary>
    public int PoolThreadsBlocked => Volatile.Read(ref _poolThreadsBlocked);

    /// <summary>Calls (synchronous or I/O) that met the silence.</summary>
    public int Entered => Volatile.Read(ref _entered);

    /// <summary>Reads and writes pending in the silence right now.</summary>
    public int PendingIo => Volatile.Read(ref _pending);

    /// <summary>Writers opened on upload objects (not the share check's) outside a silence.</summary>
    public int WritersOpened => Volatile.Read(ref _writersOpened);

    /// <summary>Reads and writes that blocked the thread issuing them in the silence (<c>blockIo: true</c>).</summary>
    public int IoBlocked => Volatile.Read(ref _ioBlocked);

    /// <summary>
    /// From now on the share is silent; with <paramref name="blockIo"/> a read or write blocks the thread that issues it
    /// instead of staying pending without one.
    /// </summary>
    public void Begin(bool blockIo = false)
    {
        lock (_gate)
        {
            if (_silence is not null)
            {
                return;
            }

            _silence = new ManualResetEvent(false);
            _events.Add(_silence);
            _ioSilence = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _blockIo = blockIo;
        }
    }

    /// <summary>
    /// The share answers again: what waited fails (or, with <paramref name="answer"/>, completes late), what comes now goes
    /// through.
    /// </summary>
    public void End(bool answer = false)
    {
        ManualResetEvent? silence;
        TaskCompletionSource<bool>? io;
        lock (_gate)
        {
            silence = _silence;
            io = _ioSilence;
            _silence = null;
            _ioSilence = null;
            Volatile.Write(ref _answer, answer);
        }

        silence?.Set();
        io?.TrySetResult(answer);
    }

    public override void Enter(ShareOperation operation, string key)
    {
        ManualResetEvent? silence;
        lock (_gate)
        {
            silence = _silence;
        }

        if (silence is null)
        {
            if (operation == ShareOperation.OpenWrite && key.StartsWith(BlobKeys.TemporaryPrefix, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _writersOpened);
            }

            return;
        }

        Interlocked.Increment(ref _entered);
        BlockIn(silence);
    }

    public override async ValueTask EnterIoAsync(ShareOperation operation, string key)
    {
        TaskCompletionSource<bool>? silence;
        ManualResetEvent? blocking;
        lock (_gate)
        {
            silence = _ioSilence;
            blocking = _blockIo ? _silence : null;
        }

        if (silence is null)
        {
            return;
        }

        Interlocked.Increment(ref _entered);
        if (blocking is not null)
        {
            // The door forced open: the issuing call itself blocks, synchronously, before it returns anything.
            Interlocked.Increment(ref _ioBlocked);
            BlockIn(blocking);
            return;
        }

        Interlocked.Increment(ref _pending);
        bool answer;
        try
        {
            answer = await silence.Task.ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _pending);
        }

        if (answer)
        {
            return;
        }

        throw new IOException("The specified network name is no longer available.", ErrorNetNameDeleted);
    }

    /// <summary>Blocks this thread until the silence ends, counted; then goes through or fails as <see cref="End"/> said.</summary>
    private void BlockIn(ManualResetEvent silence)
    {
        if (Thread.CurrentThread.IsThreadPoolThread)
        {
            Interlocked.Increment(ref _poolThreadsBlocked);
        }

        int now = Interlocked.Increment(ref _blocked);
        int max;
        while (now > (max = Volatile.Read(ref _maxBlocked)) && Interlocked.CompareExchange(ref _maxBlocked, now, max) != max)
        {
        }

        try
        {
            silence.WaitOne();
        }
        finally
        {
            Interlocked.Decrement(ref _blocked);
        }

        if (Volatile.Read(ref _answer))
        {
            return;
        }

        throw new IOException("The specified network name is no longer available.", ErrorNetNameDeleted);
    }

    public void Dispose()
    {
        End();
        lock (_gate)
        {
            foreach (ManualResetEvent silence in _events)
            {
                silence.Dispose();
            }

            _events.Clear();
        }
    }
}
