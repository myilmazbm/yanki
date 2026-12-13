using System.Runtime.CompilerServices;

// The share's test seam (ShareCallHook) and the store's counters are internal; the tests that drive a silent share reach them.
[assembly: InternalsVisibleTo("Yanki.UnitTests")]
[assembly: InternalsVisibleTo("Yanki.IntegrationTests")]

namespace Yanki.Files;

/// <summary>The store's calls that touch the share (event 4003 names one; a closed set).</summary>
internal enum ShareOperation
{
    /// <summary>Creating a temporary object.</summary>
    Create,

    /// <summary>Opening an object for writing.</summary>
    OpenWrite,

    /// <summary>Opening an object for reading.</summary>
    OpenRead,

    /// <summary>Reading an object's length and time.</summary>
    Info,

    /// <summary>Moving (renaming) an object.</summary>
    Move,

    /// <summary>Deleting an object.</summary>
    Delete,

    /// <summary>Listing objects under a prefix.</summary>
    List,

    /// <summary>A write on an open writer.</summary>
    Write,

    /// <summary>A read on an open reader.</summary>
    Read,

    /// <summary>Flushing a writer to stable storage.</summary>
    Flush,

    /// <summary>Closing a writer.</summary>
    CloseWriter,

    /// <summary>Closing a reader.</summary>
    CloseReader,
}

/// <summary>
/// Test seam of <see cref="ShareBlobStore"/>: what a silent SMB server does to the store's calls. Production has none.
/// </summary>
internal abstract class ShareCallHook
{
    /// <summary>
    /// Runs where the store makes a synchronous file system call (open, create, info, move, delete, list, flush, close), on
    /// the thread that makes it: it may block that thread or throw, as a call on a silent share does. <paramref name="key"/> is
    /// the call's key (a listing's prefix).
    /// </summary>
    public abstract void Enter(ShareOperation operation, string key);

    /// <summary>
    /// Runs before an asynchronous read or write on an open handle, on the thread that issues it (a worker of the store): it
    /// may stay pending without a thread (overlapped I/O waiting for the server), block that thread before returning (a
    /// write the file system completes synchronously), or throw.
    /// </summary>
    public abstract ValueTask EnterIoAsync(ShareOperation operation, string key);
}
