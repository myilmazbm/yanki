namespace Yanki.Core.Files;

/// <summary>
/// Where file bytes live (M4 plan T8): an SMB/DFS share, or a local folder on a single node and in tests (a path is a
/// path). Keys are relative, lower-case paths made by <see cref="BlobKeys"/> from ids only; a name a user gave is never part
/// of a key, and every call refuses a key <see cref="BlobKeys.IsValid"/> rejects.
/// </summary>
/// <remarks>
/// <para>Rules every caller relies on (docs/data-model.md "Dosya deposu"):</para>
/// <list type="bullet">
/// <item>A temporary object is created once (<see cref="CreateTemporaryAsync"/>) and then written by any number of
/// writers on any node at the offsets they own (<see cref="OpenWriterAsync"/>). No writer handle shares delete, so a
/// move while a writer is open fails with <see cref="BlobBusyException"/> ("retry") instead of letting a late write land
/// in the final object.</item>
/// <item>Bytes are proven by SQL, never by the object: unwritten ranges read as zeros, and an object's length says nothing
/// about which parts arrived.</item>
/// <item><see cref="MoveAsync"/> is repeatable: a move whose source is gone and whose destination exists reports
/// <see cref="BlobMoveResult.AlreadyMoved"/>.</item>
/// <item>A missing or unreachable store is <see cref="BlobStoreUnavailableException"/>, never "not found" and never an
/// empty listing: a sweeper must not read an outage as missing files.</item>
/// <item>No call holds a SQL transaction; callers do not hold one open across a call either (share I/O can take seconds).</item>
/// </list>
/// </remarks>
public interface IBlobStore
{
    /// <summary>True when a share (or folder) is configured (<c>Yanki:Files:ShareUnc</c>).</summary>
    bool IsConfigured { get; }

    /// <summary>Creates the empty temporary object <paramref name="key"/>. Succeeds when it already exists.</summary>
    Task CreateTemporaryAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Opens an existing temporary object for writing at offsets. Several writers (in this process or on other nodes)
    /// may hold the same object open; each writes only the ranges it owns.
    /// </summary>
    /// <exception cref="BlobNotFoundException">The object does not exist (expired and swept, or never created).</exception>
    Task<IBlobWriter> OpenWriterAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Opens an object for reading: a seekable, unbuffered stream whose <see cref="Stream.Length"/> is the object's
    /// length; read a range by seeking. The handle shares read, write and delete, so it blocks neither writers nor a move
    /// nor a delete.
    /// </summary>
    /// <exception cref="BlobNotFoundException">The object does not exist.</exception>
    Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken);

    /// <summary>Length and last write time of <paramref name="key"/>, or null when it does not exist.</summary>
    Task<BlobInfo?> GetInfoAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Moves <paramref name="sourceKey"/> to <paramref name="destinationKey"/> (a rename on the same share), creating the
    /// destination's folders. Never overwrites.
    /// </summary>
    /// <returns><see cref="BlobMoveResult.Moved"/>, or <see cref="BlobMoveResult.AlreadyMoved"/> when the source is gone
    /// and the destination exists (a repeated move).</returns>
    /// <exception cref="BlobNotFoundException">Neither the source nor the destination exists.</exception>
    /// <exception cref="BlobConflictException">Both exist.</exception>
    /// <exception cref="BlobBusyException">A handle without delete sharing (a writer) is open on the source: retry later.</exception>
    Task<BlobMoveResult> MoveAsync(string sourceKey, string destinationKey, CancellationToken cancellationToken);

    /// <summary>Deletes <paramref name="key"/>. Returns false when it did not exist.</summary>
    /// <exception cref="BlobBusyException">A handle without delete sharing is open on it: retry later.</exception>
    Task<bool> DeleteAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Every object under <paramref name="prefix"/> (a key prefix ending in <c>/</c>, for example
    /// <see cref="BlobKeys.TemporaryPrefix"/> or <see cref="BlobKeys.FinalMonthPrefix"/>), in no particular order.
    /// Files under the prefix whose relative path is not a valid key are skipped.
    /// </summary>
    IAsyncEnumerable<BlobInfo> ListAsync(string prefix, CancellationToken cancellationToken);
}

/// <summary>A writer on one temporary object (<see cref="IBlobStore.OpenWriterAsync"/>). Dispose closes the handle.</summary>
public interface IBlobWriter : IAsyncDisposable
{
    /// <summary>Writes <paramref name="data"/> at <paramref name="offset"/>.</summary>
    ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken);

    /// <summary>Flushes everything written through this writer to stable storage (FlushFileBuffers). Call before recording a part.</summary>
    ValueTask FlushAsync(CancellationToken cancellationToken);
}

/// <summary>An object in the store.</summary>
/// <param name="Key">Its key.</param>
/// <param name="Length">Length in bytes.</param>
/// <param name="LastModified">Last write time (UTC), as the file system reports it.</param>
public sealed record BlobInfo(string Key, long Length, DateTimeOffset LastModified);

/// <summary>Outcome of <see cref="IBlobStore.MoveAsync"/>.</summary>
public enum BlobMoveResult
{
    /// <summary>The object was moved now.</summary>
    Moved,

    /// <summary>The source was already gone and the destination exists: an earlier move did it.</summary>
    AlreadyMoved,
}

/// <summary>A blob store failure. Messages carry keys at most, never a user's file name.</summary>
public class BlobStoreException : IOException
{
    public BlobStoreException()
    {
    }

    public BlobStoreException(string message)
        : base(message)
    {
    }

    public BlobStoreException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The object does not exist (and the store itself is reachable).</summary>
public sealed class BlobNotFoundException : BlobStoreException
{
    public BlobNotFoundException()
    {
    }

    public BlobNotFoundException(string message)
        : base(message)
    {
    }

    public BlobNotFoundException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>A sharing violation: another handle blocks the operation. Retry later.</summary>
public sealed class BlobBusyException : BlobStoreException
{
    public BlobBusyException()
    {
    }

    public BlobBusyException(string message)
        : base(message)
    {
    }

    public BlobBusyException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>A move found both its source and its destination.</summary>
public sealed class BlobConflictException : BlobStoreException
{
    public BlobConflictException()
    {
    }

    public BlobConflictException(string message)
        : base(message)
    {
    }

    public BlobConflictException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The store is not configured, its root is missing, or the share cannot be reached or refuses this identity. File
/// endpoints answer 503; jobs retry later. The store also reports it to <see cref="IFileShareStatus"/>.
/// </summary>
public sealed class BlobStoreUnavailableException : BlobStoreException
{
    public BlobStoreUnavailableException()
    {
    }

    public BlobStoreUnavailableException(string message)
        : base(message)
    {
    }

    public BlobStoreUnavailableException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
