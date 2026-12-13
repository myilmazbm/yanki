using System.Runtime.CompilerServices;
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
/// <para>Metadata calls (exists, move, delete, list) are synchronous file system calls run on the calling thread; on a
/// dead share they can block for the SMB client's timeout. File endpoints consult <see cref="IFileShareStatus"/> first, so
/// that wait is paid by the probe, not by requests.</para>
/// </remarks>
public sealed class ShareBlobStore : IBlobStore
{
    private readonly string? _root;
    private readonly IFileShareStatus? _status;

    /// <summary>Creates the store over <c>Yanki:Files:ShareUnc</c>.</summary>
    public ShareBlobStore(IOptions<FilesOptions> options, IFileShareStatus status)
        : this(ArgumentGuard(options).Value.ShareUnc, status)
    {
    }

    /// <summary>Creates the store over <paramref name="root"/> (a fully qualified folder; empty: not configured).</summary>
    public ShareBlobStore(string? root, IFileShareStatus? status = null)
    {
        _status = status;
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

    /// <inheritdoc />
    public Task CreateTemporaryAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = PathOf(key);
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

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IBlobWriter> OpenWriterAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = PathOf(key);
        try
        {
            Hook?.Enter(ShareOperation.OpenWrite, key);

            // Never FileShare.Delete: a move must fail while a writer is open (files study, point 2).
            SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, FileOptions.Asynchronous);
            return Task.FromResult<IBlobWriter>(new Writer(this, key, handle));
        }
        catch (Exception ex) when (IsFileSystemError(ex))
        {
            throw Translate(ex, key);
        }
    }

    /// <inheritdoc />
    public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = PathOf(key);
        try
        {
            Hook?.Enter(ShareOperation.OpenRead, key);

            // bufferSize 0: no FileStream buffer (callers read large blocks or hand the stream to the response).
            Stream stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 0,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Task.FromResult(stream);
        }
        catch (Exception ex) when (IsFileSystemError(ex))
        {
            throw Translate(ex, key);
        }
    }

    /// <inheritdoc />
    public Task<BlobInfo?> GetInfoAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = PathOf(key);
        try
        {
            Hook?.Enter(ShareOperation.Info, key);
            var info = new FileInfo(path);
            if (info.Exists)
            {
                return Task.FromResult<BlobInfo?>(new BlobInfo(key, info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
            }

            RequireRoot();
            return Task.FromResult<BlobInfo?>(null);
        }
        catch (Exception ex) when (IsFileSystemError(ex))
        {
            throw Translate(ex, key);
        }
    }

    /// <inheritdoc />
    public Task<BlobMoveResult> MoveAsync(string sourceKey, string destinationKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string source = PathOf(sourceKey);
        string destination = PathOf(destinationKey);
        try
        {
            Hook?.Enter(ShareOperation.Move, sourceKey);
            if (!File.Exists(source))
            {
                RequireRoot();
                return File.Exists(destination)
                    ? Task.FromResult(BlobMoveResult.AlreadyMoved)
                    : throw new BlobNotFoundException($"Neither '{sourceKey}' nor '{destinationKey}' exists.");
            }

            EnsureParent(destination, destinationKey);
            File.Move(source, destination, overwrite: false);
            return Task.FromResult(BlobMoveResult.Moved);
        }
        catch (IOException ex) when (Win32Code(ex) is ErrorFileExists or ErrorAlreadyExists)
        {
            // The destination exists. If the source vanished meanwhile, a concurrent move did the work.
            return File.Exists(source)
                ? throw new BlobConflictException($"Both '{sourceKey}' and '{destinationKey}' exist.", ex)
                : Task.FromResult(BlobMoveResult.AlreadyMoved);
        }
        catch (Exception ex) when (IsFileSystemError(ex))
        {
            throw Translate(ex, sourceKey);
        }
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = PathOf(key);
        try
        {
            Hook?.Enter(ShareOperation.Delete, key);
            if (!File.Exists(path))
            {
                RequireRoot();
                return Task.FromResult(false);
            }

            File.Delete(path);
            return Task.FromResult(true);
        }
        catch (Exception ex) when (IsFileSystemError(ex))
        {
            throw Translate(ex, key);
        }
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
        IEnumerator<FileInfo> files;
        try
        {
            Hook?.Enter(ShareOperation.List, prefix);
            if (!Directory.Exists(directory))
            {
                RequireRoot();
                yield break;
            }

            files = new DirectoryInfo(directory)
                .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = 0 })
                .GetEnumerator();
        }
        catch (Exception ex) when (IsFileSystemError(ex))
        {
            throw Translate(ex, prefix);
        }

        using (files)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                BlobInfo? next;
                try
                {
                    if (!files.MoveNext())
                    {
                        yield break;
                    }

                    FileInfo file = files.Current;
                    string key = file.FullName[root.Length..].Replace(Path.DirectorySeparatorChar, '/');
                    next = BlobKeys.IsValid(key)
                        ? new BlobInfo(key, file.Length, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero))
                        : null;
                }
                catch (Exception ex) when (IsFileSystemError(ex))
                {
                    throw Translate(ex, prefix);
                }

                if (next is not null)
                {
                    yield return next;
                }

                // Long listings yield the thread now and then; the enumeration itself is synchronous.
                await Task.CompletedTask.ConfigureAwait(false);
            }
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
    /// the network path to it), so the step is <see cref="Core.Domain.ShareProbeStep.Root"/>, with the call's HRESULT.
    /// </summary>
    private void ReportUnavailable(int? errorCode)
    {
        if (_status is FileShareStatus status)
        {
            status.ReportUnavailable(Core.Domain.ShareProbeStep.Root, errorCode);
        }
        else
        {
            _status?.ReportUnavailable();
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

    private sealed class Writer(ShareBlobStore store, string key, SafeFileHandle handle) : IBlobWriter
    {
        public async ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            try
            {
                if (store.Hook is { } hook)
                {
                    await hook.EnterIoAsync(ShareOperation.Write, key).ConfigureAwait(false);
                }

                await RandomAccess.WriteAsync(handle, data, offset, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsFileSystemError(ex))
            {
                throw store.Translate(ex, key);
            }
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                store.Hook?.Enter(ShareOperation.Flush, key);
                RandomAccess.FlushToDisk(handle);
                return ValueTask.CompletedTask;
            }
            catch (Exception ex) when (IsFileSystemError(ex))
            {
                throw store.Translate(ex, key);
            }
        }

        public ValueTask DisposeAsync()
        {
            try
            {
                store.Hook?.Enter(ShareOperation.CloseWriter, key);
            }
            catch (Exception ex) when (IsFileSystemError(ex))
            {
                // A close that fails closes the handle all the same.
            }

            handle.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
