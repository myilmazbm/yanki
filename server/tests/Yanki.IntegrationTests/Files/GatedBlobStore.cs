using System.Runtime.CompilerServices;
using Yanki.Core.Files;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// A share that misbehaves the way a dead SMB server does, around a real store: while <see cref="Hang"/> is on, every call
/// waits, ignoring its cancellation token as a blocked file system call would, until <see cref="Release"/>; with
/// <see cref="Delay"/> every call is that much slower. Counts the calls that entered, and those of the share probe
/// (keys under <c>probe/</c>) separately. <see cref="Hold"/> is the other use: it holds one step of a working share (the
/// file check's first call on a completed file) so a test can order the check after something else.
/// </summary>
internal sealed class GatedBlobStore(IBlobStore inner) : IBlobStore
{
    private readonly Lock _gate = new();
    private TaskCompletionSource? _hung;
    private (Func<string, bool> Keys, TaskCompletionSource Gate)? _held;
    private int _calls;
    private int _probeCalls;
    private int _heldCalls;

    /// <summary>Added to every call.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>Calls that entered while the store hung.</summary>
    public int HungCalls => Volatile.Read(ref _calls);

    /// <summary>Of <see cref="HungCalls"/>, those of the share probe.</summary>
    public int HungProbeCalls => Volatile.Read(ref _probeCalls);

    public bool IsConfigured => inner.IsConfigured;

    /// <summary>From now on every call waits until <see cref="Release"/>.</summary>
    public void Hang()
    {
        lock (_gate)
        {
            _hung ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Release()
    {
        TaskCompletionSource? hung;
        lock (_gate)
        {
            hung = _hung;
            _hung = null;
        }

        hung?.TrySetResult();
    }

    /// <summary>Calls of <see cref="GetInfoAsync"/> that reached the <see cref="Hold"/>.</summary>
    public int HeldCalls => Volatile.Read(ref _heldCalls);

    /// <summary>
    /// From now on <see cref="GetInfoAsync"/> of a key <paramref name="keys"/> selects waits until <see cref="ReleaseHeld"/>.
    /// Unlike <see cref="Hang"/> the wait honours its cancellation token (a held step, not a dead share). The file check
    /// asks for a completed file's information (<c>files/…</c>) before it reads it, and no upload path does: holding
    /// <see cref="BlobKeys.FinalPrefix"/> holds the checks and nothing else a test drives.
    /// </summary>
    public void Hold(Func<string, bool> keys)
    {
        lock (_gate)
        {
            _held ??= (keys, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }
    }

    /// <summary>Lets every held call go on; later calls are not held.</summary>
    public void ReleaseHeld()
    {
        TaskCompletionSource? gate;
        lock (_gate)
        {
            gate = _held?.Gate;
            _held = null;
        }

        gate?.TrySetResult();
    }

    public async Task CreateTemporaryAsync(string key, CancellationToken cancellationToken)
    {
        await EnterAsync(key);
        await inner.CreateTemporaryAsync(key, cancellationToken);
    }

    public async Task<IBlobWriter> OpenWriterAsync(string key, CancellationToken cancellationToken)
    {
        await EnterAsync(key);
        return await inner.OpenWriterAsync(key, cancellationToken);
    }

    public async Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        await EnterAsync(key);
        return await inner.OpenReadAsync(key, cancellationToken);
    }

    public async Task<BlobInfo?> GetInfoAsync(string key, CancellationToken cancellationToken)
    {
        await EnterAsync(key);
        Task? held;
        lock (_gate)
        {
            held = _held is { } h && h.Keys(key) ? h.Gate.Task : null;
        }

        if (held is not null)
        {
            Interlocked.Increment(ref _heldCalls);
            await held.WaitAsync(cancellationToken);
        }

        return await inner.GetInfoAsync(key, cancellationToken);
    }

    public async Task<BlobMoveResult> MoveAsync(string sourceKey, string destinationKey, CancellationToken cancellationToken)
    {
        await EnterAsync(sourceKey);
        return await inner.MoveAsync(sourceKey, destinationKey, cancellationToken);
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken)
    {
        await EnterAsync(key);
        return await inner.DeleteAsync(key, cancellationToken);
    }

    public async IAsyncEnumerable<BlobInfo> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await EnterAsync(prefix);
        await foreach (BlobInfo info in inner.ListAsync(prefix, cancellationToken))
        {
            yield return info;
        }
    }

    private async Task EnterAsync(string key)
    {
        Task? hung;
        lock (_gate)
        {
            hung = _hung?.Task;
        }

        if (hung is not null)
        {
            Interlocked.Increment(ref _calls);
            if (key.StartsWith("probe/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _probeCalls);
            }

            await hung;
        }

        if (Delay > TimeSpan.Zero)
        {
            await Task.Delay(Delay, CancellationToken.None);
        }
    }
}
