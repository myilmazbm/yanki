using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;
using Yanki.Core.Configuration;
using Yanki.Core.Files;

namespace Yanki.Files;

/// <summary>
/// <see cref="IBlobStore"/> over a folder: the SMB/DFS share of <c>Yanki:Files:ShareUnc</c>, or a local folder (a path is a
/// path). Open and share modes are the files study's (M4 plan T8): the creator <c>CreateNew</c> with read/write sharing,
/// writers <c>Open</c>/<c>Write</c> sharing read and write but never delete, readers sharing read, write and delete.
/// </summary>
/// <remarks>
/// <para>The root is never created here: a missing root is an outage (<see cref="BlobStoreUnavailableException"/>), not an
/// empty store. Every "not found" is checked against the root first, so an unreachable share is never reported as a
/// missing object or an empty listing.</para>
/// <para>A file server that goes silent blocks file system calls for the SMB client's own time (m4-share-silence;
/// docs/m4-measurements.md 12.2). So no call of this store runs on its caller's thread: every synchronous file system call
/// (create, open, information, move, delete, list, flush, close, and the root check behind a failure) runs on the store's
/// own bounded workers (<see cref="ShareCallWorkers"/>, <c>Yanki:Files:ShareCallWorkers</c>), and reads and writes on an
/// open handle are overlapped I/O issued on workers too and awaited without a thread (m4-share-writes: a write the file
/// system completes synchronously blocks a worker, never the caller). Three lanes: the requests' (opens, flushes, closes
/// and the rest; <c>ShareCallWorkers</c> threads), the I/O lane (as many again, only to issue reads and writes on open
/// handles of requests, so an issue never waits behind a flush), and the share check's own (one worker outside both, for
/// all of the check's calls, its reads and writes included, so it never waits behind requests). A silent share holds at
/// most twice <c>ShareCallWorkers</c> plus one threads. Every call has a limit, the share check's own
/// (<c>ShareProbeTimeoutSeconds</c>): a caller waits at most that long for a worker and that long for its call; a call that
/// finds no free worker is "unavailable" for its caller and says nothing about the share (nothing is marked). The first
/// call that runs longer marks the share unavailable (<see cref="FileShareStatus"/>, recorded for <c>yanki doctor</c>, event
/// 4003) and its caller gets <see cref="BlobStoreUnavailableException"/> at that moment; the next requests are refused by
/// the status without touching the share. A call that returns after its caller left is cleaned up and otherwise ignored (a
/// handle opened late is closed; its failure does not mark the share). With the share known down, closing a handle is not
/// awaited.</para>
/// </remarks>
public sealed partial class ShareBlobStore : IBlobStore
{
    /// <summary>The most bytes one read or write on the share asks for; longer reads and writes are split.</summary>
    /// <remarks>
    /// With the default limit (5 s) a share that moves less than 1 MiB in 5 s (about 0.2 MiB/s) for one call is taken for a
    /// silent one. A part (8 MiB) is written in blocks of <c>FileUploads.ReceiveBlockBytes</c> (1 MiB); the download's
    /// copy reads 64 KiB at a time; the file check reads in its blocks, at most this per call.
    /// </remarks>
    internal const int MaxIoBytes = 1024 * 1024;

    /// <summary>
    /// The most a reader fetches ahead of a sequential read (m4-share-writes, the lead's D2): one open download holds at most
    /// this much (or its own read's size, if larger) between its reads.
    /// </summary>
    internal const int ReadAheadBytes = 256 * 1024;

    /// <summary>Directory entries taken per worker call while listing.</summary>
    internal const int ListBatch = 256;

    /// <summary>
    /// The gauge of the store's workers inside a call now (<c>Yanki.Files</c> meter), by <c>lane</c>: <c>requests</c> (bounded
    /// by <c>Yanki:Files:ShareCallWorkers</c>), <c>io</c> (issuing reads and writes; the same bound) and <c>check</c> (the
    /// share check's own worker, 0 or 1).
    /// </summary>
    public const string WorkersInUseInstrument = "yanki.files.share.workers_in_use";

    /// <summary>Workers of the share check's own lane (outside <c>Yanki:Files:ShareCallWorkers</c>).</summary>
    internal const int CheckLaneWorkers = 1;

    // Set by the share check (FileShareProbe) for the calls of its own async flow; an async method's change does not flow
    // back to its caller, so it never reaches a request.
    private static readonly AsyncLocal<bool> CheckFlow = new();

    // Set by yanki doctor's share check (FileShareDoctorCheck) for the calls of its own async flow (m4-share-outage-polish,
    // the lead's decision 2): a call of a diagnostic run that exceeds its limit is the run's finding, not the node's state.
    private static readonly AsyncLocal<bool> DiagnosticFlow = new();

    private readonly string? _root;
    private readonly IFileShareStatus? _status;
    private readonly ShareCallWorkers _workers;
    private readonly ShareCallWorkers _ioLane;
    private readonly ShareCallWorkers _checkLane;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private int _openHandles;

    /// <summary>Creates the store over <c>Yanki:Files:ShareUnc</c> with the default clock and no log.</summary>
    public ShareBlobStore(IOptions<FilesOptions> options, IFileShareStatus status)
        : this(options, status, TimeProvider.System, NullLogger<ShareBlobStore>.Instance)
    {
    }

    /// <summary>Creates the store over <c>Yanki:Files:ShareUnc</c>, its workers and its limit from <c>Yanki:Files</c>.</summary>
    public ShareBlobStore(IOptions<FilesOptions> options, IFileShareStatus status, TimeProvider time, ILogger<ShareBlobStore> logger)
        : this(
            ArgumentGuard(options).Value.ShareUnc,
            status,
            options.Value.ShareCallWorkers,
            TimeSpan.FromSeconds(options.Value.ShareProbeTimeoutSeconds),
            time,
            logger)
    {
    }

    /// <summary>
    /// Creates the store over <c>Yanki:Files:ShareUnc</c> (as above) and its gauge of workers in use
    /// (<see cref="WorkersInUseInstrument"/>) on the <c>Yanki.Files</c> meter.
    /// </summary>
    public ShareBlobStore(IOptions<FilesOptions> options, IFileShareStatus status, TimeProvider time, ILogger<ShareBlobStore> logger, IMeterFactory meters)
        : this(options, status, time, logger)
    {
        ArgumentNullException.ThrowIfNull(meters);
        Meter meter = meters.Create(Core.Diagnostics.YankiInstruments.Meters.Files);
        meter.CreateObservableGauge(
            WorkersInUseInstrument,
            () => new Measurement<int>[]
            {
                new(_workers.Busy, new KeyValuePair<string, object?>("lane", "requests")),
                new(_ioLane.Busy, new KeyValuePair<string, object?>("lane", "io")),
                new(_checkLane.Busy, new KeyValuePair<string, object?>("lane", "check")),
            },
            "{worker}",
            "File share workers inside a call now: requests and io (each at most Yanki:Files:ShareCallWorkers) and the share check's own lane.");
    }

    /// <summary>Creates the store over <paramref name="root"/> (a fully qualified folder; empty: not configured).</summary>
    public ShareBlobStore(string? root, IFileShareStatus? status = null)
        : this(root, status, new FilesOptions().ShareCallWorkers, TimeSpan.FromSeconds(new FilesOptions().ShareProbeTimeoutSeconds), TimeProvider.System, logger: null)
    {
    }

    /// <summary>Creates the store with explicit workers and limit (tests).</summary>
    internal ShareBlobStore(string? root, IFileShareStatus? status, int workers, TimeSpan limit, TimeProvider time, ILogger? logger)
    {
        _status = status;
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? NullLogger.Instance;
        _workers = new ShareCallWorkers(workers, limit, _time, ReportTimeout);
        _ioLane = new ShareCallWorkers(workers, limit, _time, ReportTimeout, name: "yanki-share-io");
        _checkLane = new ShareCallWorkers(CheckLaneWorkers, limit, _time, ReportTimeout, failWhenHeld: true, name: "yanki-share-check");
        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        string expanded = Path.GetFullPath(Environment.ExpandEnvironmentVariables(root.Trim()));
        _root = Path.EndsInDirectorySeparator(expanded) ? expanded : expanded + Path.DirectorySeparatorChar;
    }

    /// <inheritdoc />
    public bool IsConfigured => _root is not null;

    /// <summary>The root folder (with a trailing separator), or null when not configured.</summary>
    public string? Root => _root;

    /// <summary>Test seam: runs where the store touches the file system (<see cref="ShareCallHook"/>).</summary>
    internal ShareCallHook? Hook { get; set; }

    /// <summary>The requests' workers (their bound and how many threads they hold).</summary>
    internal ShareCallWorkers Workers => _workers;

    /// <summary>The I/O lane: issues the reads and writes of requests' open handles (as many threads as the requests').</summary>
    internal ShareCallWorkers IoLane => _ioLane;

    /// <summary>The share check's own lane.</summary>
    internal ShareCallWorkers CheckLane => _checkLane;

    /// <summary>The lane of the current flow: the share check's own, or the requests'.</summary>
    private ShareCallWorkers Lane => CheckFlow.Value ? _checkLane : _workers;

    /// <summary>
    /// From here on, the calls the current async flow makes on a <see cref="ShareBlobStore"/> run on the share check's own
    /// lane (<see cref="FileShareProbe"/> calls it first; the change ends with the calling async method).
    /// </summary>
    internal static void EnterCheckLane() => CheckFlow.Value = true;

    /// <summary>
    /// From here on, the calls the current async flow makes are a diagnostic tool's (<c>yanki doctor</c>'s share check,
    /// which runs in its own process and writes into the node's log folder): a call over its limit still fails its caller
    /// with <see cref="BlobStoreUnavailableException"/>, but writes no event 4003 and does not mark the status for it: both
    /// are the node's statements about the node. The change ends with the calling async method.
    /// </summary>
    internal static void EnterDiagnosticFlow() => DiagnosticFlow.Value = true;

    /// <summary>Handles this store opened and has not closed yet (writers, readers, and handles that opened late).</summary>
    internal int OpenHandles => Volatile.Read(ref _openHandles);

    /// <summary>A call's limit.</summary>
    internal TimeSpan Limit => _workers.Limit;

    /// <inheritdoc />
    public Task CreateTemporaryAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = PathOf(key);
        return CallAsync(
            ShareOperation.Create,
            () =>
            {
                try
                {
                    Hook?.Enter(ShareOperation.Create, key);
                }
                catch (Exception ex) when (IsFileSystemError(ex))
                {
                    throw Translate(ex, key);
                }

                EnsureParent(path, key);
                try
                {
                    using SafeFileHandle handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
                }
                catch (IOException ex) when (Win32Code(ex) is ErrorFileExists or ErrorAlreadyExists)
                {
                    // Idempotent: the object is there.
                }
                catch (Exception ex) when (IsFileSystemError(ex))
                {
                    throw Translate(ex, key);
                }

                return true;
            },
            late: null,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<IBlobWriter> OpenWriterAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = PathOf(key);
        return OpenWriterCoreAsync(path, key, cancellationToken);
    }

    /// <inheritdoc />
    public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = PathOf(key);
        return OpenReadCoreAsync(path, key, cancellationToken);
    }

    /// <inheritdoc />
    public Task<BlobInfo?> GetInfoAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = PathOf(key);
        return CallAsync(
            ShareOperation.Info,
            () =>
            {
                try
                {
                    Hook?.Enter(ShareOperation.Info, key);
                    var info = new FileInfo(path);
                    if (info.Exists)
                    {
                        return new BlobInfo(key, info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
                    }

                    RequireRoot();
                    return null;
                }
                catch (Exception ex) when (IsFileSystemError(ex))
                {
                    throw Translate(ex, key);
                }
            },
            late: null,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<BlobMoveResult> MoveAsync(string sourceKey, string destinationKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string source = PathOf(sourceKey);
        string destination = PathOf(destinationKey);
        return CallAsync(ShareOperation.Move, () => Move(source, sourceKey, destination, destinationKey), late: null, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = PathOf(key);
        return CallAsync(
            ShareOperation.Delete,
            () =>
            {
                try
                {
                    Hook?.Enter(ShareOperation.Delete, key);
                    if (!File.Exists(path))
                    {
                        RequireRoot();
                        return false;
                    }

                    File.Delete(path);
                    return true;
                }
                catch (Exception ex) when (IsFileSystemError(ex))
                {
                    throw Translate(ex, key);
                }
            },
            late: null,
            cancellationToken);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<BlobInfo> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!BlobKeys.IsValidPrefix(prefix))
        {
            throw new ArgumentException($"'{prefix}' is not a valid key prefix.", nameof(prefix));
        }

        string root = RequireConfigured();
        string directory = Path.Combine(root, prefix.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar));
        ShareCallWorkers lane = Lane;
        Listing? listing = await CallAsync(
            lane,
            ShareOperation.List,
            () =>
            {
                try
                {
                    Hook?.Enter(ShareOperation.List, prefix);
                    if (!Directory.Exists(directory))
                    {
                        RequireRoot();
                        return null;
                    }

                    return new Listing(new DirectoryInfo(directory)
                        .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = 0 })
                        .GetEnumerator());
                }
                catch (Exception ex) when (IsFileSystemError(ex))
                {
                    throw Translate(ex, prefix);
                }
            },
            late: static listing => listing?.Release(post: null),
            cancellationToken).ConfigureAwait(false);
        if (listing is null)
        {
            yield break;
        }

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                List<BlobInfo>? batch = await CallAsync(lane, ShareOperation.List, () => listing.Next(this, root, prefix), late: null, cancellationToken)
                    .ConfigureAwait(false);
                if (batch is null)
                {
                    yield break;
                }

                foreach (BlobInfo blob in batch)
                {
                    yield return blob;
                }
            }
        }
        finally
        {
            // The enumerator's close is a file system call too: on a worker, not awaited (the listing is over).
            listing.Release(lane.Post);
        }
    }

    // ERROR_FILE_EXISTS and ERROR_ALREADY_EXISTS.
    private const int ErrorFileExists = 80;
    private const int ErrorAlreadyExists = 183;

    // ERROR_SHARING_VIOLATION and ERROR_LOCK_VIOLATION: another handle blocks the call.
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;

    // The share is gone or unusable: not ready, network path and name errors, network timeouts, no logon server, disk full.
    private static readonly HashSet<int> OutageCodes =
    [
        21, 39, 51, 53, 54, 55, 59, 64, 65, 67, 112, 121, 1222, 1231, 1232, 1311, 2250,
    ];

    private static IOptions<FilesOptions> ArgumentGuard(IOptions<FilesOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options;
    }

    private static bool IsFileSystemError(Exception ex) => ex is IOException or UnauthorizedAccessException && ex is not BlobStoreException;

    private static int Win32Code(Exception ex) =>
        (ex.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000) ? ex.HResult & 0xFFFF : ex.HResult;

    /// <summary>Runs <paramref name="call"/> on a worker of the current flow's lane within the limits.</summary>
    private Task<T> CallAsync<T>(ShareOperation operation, Func<T> call, Action<T?>? late, CancellationToken cancellationToken) =>
        CallAsync(Lane, operation, call, late, cancellationToken);

    /// <summary>
    /// Runs <paramref name="call"/> on a worker of <paramref name="lane"/> within the limits; a call over its limit, or one
    /// that found no free worker (which says nothing about the share and is not reported), is "unavailable".
    /// </summary>
    private static async Task<T> CallAsync<T>(ShareCallWorkers lane, ShareOperation operation, Func<T> call, Action<T?>? late, CancellationToken cancellationToken)
    {
        try
        {
            return await lane.RunAsync(operation, call, late, cancellationToken).ConfigureAwait(false);
        }
        catch (ShareCallTimeoutException ex)
        {
            throw new BlobStoreUnavailableException(ex.Message, ex);
        }
    }

    private async Task<IBlobWriter> OpenWriterCoreAsync(string path, string key, CancellationToken cancellationToken)
    {
        ShareCallWorkers lane = Lane;
        SafeFileHandle handle = await CallAsync(
            lane,
            ShareOperation.OpenWrite,
            () =>
            {
                try
                {
                    Hook?.Enter(ShareOperation.OpenWrite, key);

                    // Never FileShare.Delete: a move must fail while a writer is open (files study, point 2).
                    return Opened(File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, FileOptions.Asynchronous));
                }
                catch (Exception ex) when (IsFileSystemError(ex))
                {
                    throw Translate(ex, key);
                }
            },
            late: Close,
            cancellationToken).ConfigureAwait(false);
        return new Writer(this, lane, key, handle);
    }

    private async Task<Stream> OpenReadCoreAsync(string path, string key, CancellationToken cancellationToken)
    {
        ShareCallWorkers lane = Lane;
        (SafeFileHandle handle, long length) = await CallAsync(
            lane,
            ShareOperation.OpenRead,
            () =>
            {
                try
                {
                    Hook?.Enter(ShareOperation.OpenRead, key);
                    SafeFileHandle opened = Opened(File.OpenHandle(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        FileOptions.Asynchronous | FileOptions.SequentialScan));
                    try
                    {
                        return (opened, RandomAccess.GetLength(opened));
                    }
                    catch
                    {
                        Close(opened);
                        throw;
                    }
                }
                catch (Exception ex) when (IsFileSystemError(ex))
                {
                    throw Translate(ex, key);
                }
            },
            late: opened => Close(opened.Item1),
            cancellationToken).ConfigureAwait(false);
        return new Reader(this, lane, key, handle, length);
    }

    /// <summary>The move, on a worker.</summary>
    private BlobMoveResult Move(string source, string sourceKey, string destination, string destinationKey)
    {
        try
        {
            Hook?.Enter(ShareOperation.Move, sourceKey);
            if (!File.Exists(source))
            {
                RequireRoot();
                return File.Exists(destination)
                    ? BlobMoveResult.AlreadyMoved
                    : throw new BlobNotFoundException($"Neither '{sourceKey}' nor '{destinationKey}' exists.");
            }

            EnsureParent(destination, destinationKey);
            File.Move(source, destination, overwrite: false);
            return BlobMoveResult.Moved;
        }
        catch (IOException ex) when (Win32Code(ex) is ErrorFileExists or ErrorAlreadyExists)
        {
            // The destination exists. If the source vanished meanwhile, a concurrent move did the work.
            try
            {
                return File.Exists(source)
                    ? throw new BlobConflictException($"Both '{sourceKey}' and '{destinationKey}' exist.", ex)
                    : BlobMoveResult.AlreadyMoved;
            }
            catch (Exception probe) when (IsFileSystemError(probe))
            {
                throw Translate(probe, sourceKey);
            }
        }
        catch (Exception ex) when (IsFileSystemError(ex))
        {
            throw Translate(ex, sourceKey);
        }
    }

    /// <summary>Counts a handle this store opened.</summary>
    private SafeFileHandle Opened(SafeFileHandle handle)
    {
        Interlocked.Increment(ref _openHandles);
        return handle;
    }

    /// <summary>Closes a handle this store opened (on a worker: closing a handle on a dead share can block too).</summary>
    private void Close(SafeFileHandle? handle)
    {
        if (handle is null)
        {
            return;
        }

        handle.Dispose();
        Interlocked.Decrement(ref _openHandles);
    }

    /// <summary>
    /// Closes <paramref name="handle"/> on a worker. With the share known down the caller does not wait (it would wait for
    /// SMB a second time; docs/m4-measurements.md 12.2); otherwise it waits within the limits, and a close over its limit
    /// is reported like any other call. The share check's closes are always awaited within the limit: they are part of what
    /// the check measures, and its lane runs no work that nobody limits while the lane is free (a check's next call would
    /// otherwise wait behind it). Never throws: the handle is closed whatever the close returns.
    /// </summary>
    private async ValueTask CloseAsync(ShareCallWorkers lane, SafeFileHandle handle, string key, ShareOperation operation)
    {
        void CloseOnWorker()
        {
            try
            {
                Hook?.Enter(operation, key);
            }
            catch (Exception ex) when (IsFileSystemError(ex))
            {
                // A close that fails closes the handle all the same.
            }
            finally
            {
                Close(handle);
            }
        }

        if (_status is { IsAvailable: false } && lane != _checkLane)
        {
            lane.Post(CloseOnWorker);
            return;
        }

        try
        {
            _ = await lane.RunAsync(
                operation,
                () =>
                {
                    CloseOnWorker();
                    return true;
                },
                late: null,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (ShareCallTimeoutException ex) when (!ex.Ran)
        {
            // No worker was free: the close waits for one without its caller (on the check's lane: behind the held call,
            // and the lane's next calls do not wait behind it).
            lane.Post(CloseOnWorker);
        }
        catch (ShareCallTimeoutException)
        {
            // Reported by the workers; the worker closes the handle when the file system returns.
        }
    }

    /// <summary>
    /// A read or write on an open handle (m4-share-writes). The call that issues it runs on a worker of the I/O lane (of the
    /// check's lane when <paramref name="lane"/>, the handle's, is the check's), never on the caller's thread and never
    /// behind an open, a flush or a close: overlapped I/O that the file system leaves pending frees the
    /// worker at once and is awaited here without a thread; one that the file system completes synchronously (Windows may,
    /// for a write that extends its file, even on an overlapped handle) blocks the worker, not the caller, and is a call
    /// like any other: a worker within the limit or "no free worker" (nothing marked, the handle not broken), then the
    /// issue and the completion together within the limit from the issue's start, counted by the gauge and the bound.
    /// </summary>
    /// <remarks>
    /// Over the limit, or when the caller leaves after the issue, the I/O is left to finish alone: <paramref name="broken"/>
    /// runs (the handle is not used again), the buffer goes back to the pool when the I/O is done, and a time-out is reported
    /// (the share is marked) and answered with <see cref="BlobStoreUnavailableException"/>. A failure reported to the caller
    /// therefore never proves that nothing was written (a write may land after its caller was answered); a success is only
    /// ever the I/O's own. On success the buffer is the caller's to return; on every other exit it is handled here. The
    /// I/O's own failure reaches the caller as the file system gives it.
    /// </remarks>
    private async ValueTask<int> IoAsync(
        ShareCallWorkers lane,
        ShareOperation operation,
        IoBlock block,
        Func<byte[], Task<int>> issue,
        Action broken,
        CancellationToken cancellationToken)
    {
        // The check's reads and writes stay on its own lane (it never waits behind requests); a request's go to the I/O lane.
        ShareCallWorkers issuer = lane == _checkLane ? _checkLane : _ioLane;
        Task<int> io;
        try
        {
            // On the worker: the issuing call returns the pending I/O (or, if the file system completed it on the spot, the
            // done one). A call refused by its caller first never reaches the share.
            io = await issuer.RunAsync(
                operation,
                () => block.TryIssue(_time.GetTimestamp()) ? issue(block.Array) : Task.FromResult(0),
                late: block.ReturnWhenDone,
                cancellationToken).ConfigureAwait(false);
        }
        catch (ShareCallTimeoutException ex)
        {
            // No worker (never issued: the buffer goes back now), or the issue itself blocked past the limit (reported by the
            // workers; the late action returns the buffer when the issuing call returns).
            if (!block.ReturnIfNotIssued())
            {
                broken();
            }

            throw new BlobStoreUnavailableException(ex.Message, ex);
        }
        catch (OperationCanceledException)
        {
            if (!block.ReturnIfNotIssued())
            {
                broken();
            }

            throw;
        }

        if (!io.IsCompleted)
        {
            // Issued and pending: the worker is free; the rest of the call's limit is waited for without a thread.
            TimeSpan left = issuer.Limit - _time.GetElapsedTime(block.IssuedAt);
            await ((Task)io).WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, _time, cancellationToken)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!io.IsCompleted)
            {
                broken();
                block.ReturnWhenDone(io);
                cancellationToken.ThrowIfCancellationRequested();
                ReportTimeout(operation);
                throw new BlobStoreUnavailableException(
                    $"A file share call ({operation}) did not return within {issuer.Limit.TotalSeconds:0.#} s.",
                    new ShareCallTimeoutException(operation, ran: true, issuer.Limit));
            }
        }

        try
        {
            return await io.ConfigureAwait(false);
        }
        catch
        {
            // The I/O failed: it is done with the buffer.
            block.Return();
            throw;
        }
    }

    private string RequireConfigured()
    {
        if (_root is null)
        {
            throw new BlobStoreUnavailableException("No file share is configured (Yanki:Files:ShareUnc).");
        }

        return _root;
    }

    private string PathOf(string key)
    {
        if (!BlobKeys.IsValid(key))
        {
            throw new ArgumentException($"'{key}' is not a valid blob key.", nameof(key));
        }

        string root = RequireConfigured();
        string path = Path.GetFullPath(Path.Combine(root, key.Replace('/', Path.DirectorySeparatorChar)));

        // Defence in depth: IsValid already refuses every segment that could leave the root.
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            ? path
            : throw new ArgumentException($"'{key}' resolves outside the store.", nameof(key));
    }

    /// <summary>
    /// Tells the share status that a call found the share unreachable: every such call means the share itself (its root or
    /// the network path to it), so the step is <see cref="Core.Domain.ShareProbeStep.Root"/>, with the call's HRESULT. Not
    /// for a call whose caller has left (<see cref="ShareCallWorkers.CurrentCallAbandoned"/>): a failure that arrives after
    /// a check may have found the share available again must not mark it.
    /// </summary>
    private void ReportUnavailable(int? errorCode)
    {
        if (ShareCallWorkers.CurrentCallAbandoned)
        {
            return;
        }

        if (_status is FileShareStatus status)
        {
            status.ReportUnavailable(Core.Domain.ShareProbeStep.Root, errorCode);
        }
        else
        {
            _status?.ReportUnavailable();
        }
    }

    /// <summary>
    /// A call exceeded its limit: the share is unavailable from now on, through the path a failed call uses (the finding
    /// is recorded for <c>yanki doctor</c> with the step <see cref="Core.Domain.ShareProbeStep.Timeout"/>); event 4003
    /// names the call, once per change of the node's known state. Nothing in a diagnostic flow (<see cref="EnterDiagnosticFlow"/>).
    /// </summary>
    private void ReportTimeout(ShareOperation operation)
    {
        // Called on the caller's side of the call (ShareCallWorkers, IoAsync), so the caller's flow decides.
        if (DiagnosticFlow.Value)
        {
            return;
        }

        bool changed;
        if (_status is FileShareStatus status)
        {
            changed = status.ReportUnavailable(Core.Domain.ShareProbeStep.Timeout, errorCode: null);
        }
        else
        {
            changed = _status is { IsAvailable: true };
            _status?.ReportUnavailable();
        }

        if (changed)
        {
            string call = operation.ToString();
            double limit = _workers.Limit.TotalSeconds;
            LogCallTimedOut(_logger, call, limit);
        }
    }

    /// <summary>Throws <see cref="BlobStoreUnavailableException"/> unless the root folder exists and can be reached.</summary>
    private void RequireRoot()
    {
        string root = RequireConfigured();
        if (!Directory.Exists(root))
        {
            ReportUnavailable(errorCode: null);
            throw new BlobStoreUnavailableException("The file share root is missing or cannot be reached.");
        }
    }

    /// <summary>
    /// Creates the folders above <paramref name="path"/> (below the root only, never the root itself). Translates its own
    /// failures, so a caller's "already exists" handling never mistakes a folder failure for its object's.
    /// </summary>
    private void EnsureParent(string path, string key)
    {
        string parent = Path.GetDirectoryName(path)!;
        try
        {
            if (Directory.Exists(parent))
            {
                return;
            }

            RequireRoot();
            Directory.CreateDirectory(parent);
        }
        catch (Exception ex) when (IsFileSystemError(ex))
        {
            throw Translate(ex, key);
        }
    }

    /// <summary>What a file system failure means. May look at the root (a file system call): runs on a worker.</summary>
    private BlobStoreException Translate(Exception ex, string key)
    {
        int code = Win32Code(ex);

        // The file system's own protection refused the object (m4-files-av): the content is harmful, whatever else holds.
        if (BlobInfectedException.IsInfectedCode(code))
        {
            return new BlobInfectedException($"The file system refused '{key}' as infected (0x{ex.HResult:X8}).", ex, code);
        }

        if (code is ErrorSharingViolation or ErrorLockViolation)
        {
            return new BlobBusyException($"'{key}' is held open by another handle; retry later.", ex);
        }

        if (OutageCodes.Contains(code))
        {
            ReportUnavailable(ex.HResult);
            return new BlobStoreUnavailableException($"The file share cannot be used (0x{ex.HResult:X8}).", ex);
        }

        // Not found, access denied and anything else: an outage when the root itself is gone, otherwise about this object.
        bool rootReachable;
        try
        {
            rootReachable = _root is not null && Directory.Exists(_root);
        }
        catch (Exception probe) when (IsFileSystemError(probe))
        {
            rootReachable = false;
        }

        if (!rootReachable)
        {
            ReportUnavailable(ex.HResult);
            return new BlobStoreUnavailableException("The file share root is missing or cannot be reached.", ex);
        }

        return ex switch
        {
            FileNotFoundException or DirectoryNotFoundException => new BlobNotFoundException($"'{key}' does not exist.", ex),
            UnauthorizedAccessException => new BlobBusyException(
                $"Access to '{key}' was denied (it may be pending deletion, or the account lacks rights); retry later.", ex),
            _ => new BlobStoreException($"A file share call on '{key}' failed (0x{ex.HResult:X8}).", ex),
        };
    }

    /// <summary>Translates a failure of an overlapped write on a worker (the translation may look at the root).</summary>
    private async Task<BlobStoreException> TranslateOnWorkerAsync(ShareCallWorkers lane, Exception ex, string key, ShareOperation operation)
    {
        try
        {
            return await CallAsync(lane, operation, () => Translate(ex, key), late: null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (BlobStoreUnavailableException unavailable)
        {
            return unavailable;
        }
    }

    [LoggerMessage(
        EventId = Core.Diagnostics.YankiLogEventIds.FilesStoreFirst + 3,
        Level = LogLevel.Warning,
        Message = "A file share call ({Call}) did not return within {LimitSeconds} s; the share is unavailable and file requests answer 503 until a check passes.")]
    private static partial void LogCallTimedOut(ILogger logger, string call, double limitSeconds);
}
