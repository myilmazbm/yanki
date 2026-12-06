using System.Runtime.CompilerServices;
using Yanki.Core.Files;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// A share that misbehaves the way a dead SMB server does, around a real store: while <see cref="Hang"/> is on, every call
/// waits, ignoring its cancellation token as a blocked file system call would, until <see cref="Release"/>; with
/// <see cref="Delay"/> every call is that much slower. Counts the calls that entered, and those of the share probe
/// (keys under <c>probe/</c>) separately.
/// </summary>
internal sealed class GatedBlobStore(IBlobStore inner) : IBlobStore
{
    private readonly Lock _gate = new();
    private TaskCompletionSource? _hung;
    private int _calls;
    private int _probeCalls;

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
