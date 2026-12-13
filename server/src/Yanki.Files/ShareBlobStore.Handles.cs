using System.Buffers;
using Microsoft.Win32.SafeHandles;
using Yanki.Core.Files;

namespace Yanki.Files;

/// <summary>The store's open objects: a writer, a reader and a listing (m4-share-silence: none blocks its caller's thread).</summary>
public sealed partial class ShareBlobStore
{
    /// <summary>
    /// A writer on one temporary object. Writes are overlapped I/O in blocks of at most <see cref="MaxIoBytes"/>, each
    /// awaited within the limit from a buffer of the store's own (a write left to finish alone after its caller was answered
    /// never reads a buffer the caller has reused); a flush and the close run on the workers. After a call over its limit
    /// the writer is broken: every later write and flush is "unavailable" at once, without touching the share.
    /// Unverified (docs/operations.md 13.2): Windows may complete a write that extends a file synchronously even on a handle
    /// opened for overlapped I/O, and every part write extends its object; whether the SMB client does so toward a silent
    /// server was not measured. If it does, such a write blocks the caller's thread inside RandomAccess.WriteAsync and the
    /// limit does not start.
    /// </summary>
    private sealed class Writer(ShareBlobStore store, ShareCallWorkers lane, string key, SafeFileHandle handle) : IBlobWriter
    {
        private int _closed;
        private volatile bool _broken;

        public async ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            while (!data.IsEmpty)
            {
                ThrowIfBroken();
                int count = Math.Min(data.Length, MaxIoBytes);
                byte[] owned = ArrayPool<byte>.Shared.Rent(count);
                data.Span[..count].CopyTo(owned);
                Task io = WriteBlockAsync(owned, count, offset);
                try
                {
                    await store.WithinLimitAsync(
                        AsResult(io),
                        ShareOperation.Write,
                        () =>
                        {
                            _broken = true;
                            ReturnWhenDone(io, owned);
                            owned = [];
                        },
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsFileSystemError(ex))
                {
                    throw await store.TranslateOnWorkerAsync(lane, ex, key, ShareOperation.Write).ConfigureAwait(false);
                }
                finally
                {
                    if (owned.Length > 0)
                    {
                        ArrayPool<byte>.Shared.Return(owned);
                    }
                }

                offset += count;
                data = data[count..];
            }
        }

        public async ValueTask FlushAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            ThrowIfBroken();
            try
            {
                _ = await CallAsync(
                    lane,
                    ShareOperation.Flush,
                    () =>
                    {
                        try
                        {
                            store.Hook?.Enter(ShareOperation.Flush, key);
                            RandomAccess.FlushToDisk(handle);
                            return true;
                        }
                        catch (Exception ex) when (IsFileSystemError(ex))
                        {
                            throw store.Translate(ex, key);
                        }
                    },
                    late: null,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (BlobStoreUnavailableException ex) when (ex.InnerException is ShareCallTimeoutException)
            {
                _broken = true;
                throw;
            }
        }

        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _closed, 1) == 0 ? store.CloseAsync(lane, handle, key, ShareOperation.CloseWriter) : ValueTask.CompletedTask;

        private static async Task<bool> AsResult(Task io)
        {
            await io.ConfigureAwait(false);
            return true;
        }

        private async Task WriteBlockAsync(byte[] owned, int count, long offset)
        {
            if (store.Hook is { } hook)
            {
                await hook.EnterIoAsync(ShareOperation.Write, key).ConfigureAwait(false);
            }

            // Not cancellable by the caller: a caller who leaves leaves the write to finish alone (its buffer is ours).
            await RandomAccess.WriteAsync(handle, owned.AsMemory(0, count), offset, CancellationToken.None).ConfigureAwait(false);
        }

        private void ThrowIfBroken()
        {
            if (_broken)
            {
                throw new BlobStoreUnavailableException("An earlier call on this writer did not return within its limit.");
            }
        }
    }

    /// <summary>
    /// A reader: a seekable, unbuffered stream over one object, whose length is the object's when it was opened. Reads are
    /// overlapped I/O of at most <see cref="MaxIoBytes"/> into a buffer of the store's own, awaited within the limit and then
    /// copied to the caller's (a read left to finish alone never writes into memory the caller has reused). A read's own
    /// failure arrives as the file system gives it (the download watches for the file system's "infected" code). After a
    /// read over its limit the reader is broken. Synchronous reads are not offered: they would wait on the caller's thread.
    /// </summary>
    private sealed class Reader(ShareBlobStore store, ShareCallWorkers lane, string key, SafeFileHandle handle, long length) : Stream
    {
        private long _position;
        private int _closed;
        private volatile bool _broken;

        public override bool CanRead => Volatile.Read(ref _closed) == 0;

        public override bool CanSeek => Volatile.Read(ref _closed) == 0;

        public override bool CanWrite => false;

        public override long Length
        {
            get
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
                return length;
            }
        }

        public override long Position
        {
            get => _position;
            set
            {
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                _position = value;
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            if (target < 0)
            {
                throw new IOException("An attempt was made to move the position before the beginning of the stream.");
            }

            _position = target;
            return target;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (_broken)
            {
                throw new BlobStoreUnavailableException("An earlier read on this object did not return within its limit.");
            }

            long position = _position;
            if (buffer.IsEmpty || position >= length)
            {
                return 0;
            }

            int count = (int)Math.Min(Math.Min(buffer.Length, MaxIoBytes), length - position);
            byte[] owned = ArrayPool<byte>.Shared.Rent(count);
            Task<int> io = ReadBlockAsync(owned, count, position);
            try
            {
                int read = await store.WithinLimitAsync(
                    io,
                    ShareOperation.Read,
                    () =>
                    {
                        _broken = true;
                        ReturnWhenDone(io, owned);
                        owned = [];
                    },
                    cancellationToken).ConfigureAwait(false);
                owned.AsSpan(0, read).CopyTo(buffer.Span);
                _position = position + read;
                return read;
            }
            finally
            {
                if (owned.Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(owned);
                }
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("The file share's reader is read asynchronously only (ReadAsync).");

        public override int Read(Span<byte> buffer) =>
            throw new NotSupportedException("The file share's reader is read asynchronously only (ReadAsync).");

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                await store.CloseAsync(lane, handle, key, ShareOperation.CloseReader).ConfigureAwait(false);
            }

            // The handle is closed above; the base only finishes the stream's own dispose.
            await base.DisposeAsync().ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _closed, 1) == 0)
            {
                // A synchronous dispose does not wait: the close runs on a worker.
                lane.Post(() =>
                {
                    try
                    {
                        store.Hook?.Enter(ShareOperation.CloseReader, key);
                    }
                    catch (Exception ex) when (IsFileSystemError(ex))
                    {
                        // A close that fails closes the handle all the same.
                    }
                    finally
                    {
                        store.Close(handle);
                    }
                });
            }

            base.Dispose(disposing);
        }

        private async Task<int> ReadBlockAsync(byte[] owned, int count, long position)
        {
            if (store.Hook is { } hook)
            {
                await hook.EnterIoAsync(ShareOperation.Read, key).ConfigureAwait(false);
            }

            return await RandomAccess.ReadAsync(handle, owned.AsMemory(0, count), position, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A listing's enumerator, taken a batch at a time on a worker. Its close is a file system call too: whoever finishes
    /// last (the batch still running on a worker after its caller left, or the caller) closes it, once.
    /// </summary>
    private sealed class Listing(IEnumerator<FileInfo> files)
    {
        private readonly Lock _gate = new();
        private bool _busy;
        private bool _released;
        private bool _closed;

        /// <summary>The next entries (at most <see cref="ListBatch"/>), or null at the end. On a worker.</summary>
        public List<BlobInfo>? Next(ShareBlobStore store, string root, string prefix)
        {
            lock (_gate)
            {
                if (_released)
                {
                    return null;
                }

                _busy = true;
            }

            try
            {
                var batch = new List<BlobInfo>();
                while (batch.Count < ListBatch)
                {
                    if (!files.MoveNext())
                    {
                        return batch.Count == 0 ? null : batch;
                    }

                    FileInfo file = files.Current;
                    string key = file.FullName[root.Length..].Replace(Path.DirectorySeparatorChar, '/');
                    if (BlobKeys.IsValid(key))
                    {
                        batch.Add(new BlobInfo(key, file.Length, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero)));
                    }
                }

                return batch;
            }
            catch (Exception ex) when (IsFileSystemError(ex))
            {
                throw store.Translate(ex, prefix);
            }
            finally
            {
                bool close;
                lock (_gate)
                {
                    _busy = false;
                    close = _released && !_closed;
                    _closed |= close;
                }

                if (close)
                {
                    files.Dispose();
                }
            }
        }

        /// <summary>
        /// The caller is done: closes the enumerator now through <paramref name="post"/> (a worker), or leaves it to the batch
        /// still running; with no <paramref name="post"/> (on a worker already) closes it here.
        /// </summary>
        public void Release(Action<Action>? post)
        {
            bool close;
            lock (_gate)
            {
                _released = true;
                close = !_busy && !_closed;
                _closed |= close;
            }

            if (!close)
            {
                return;
            }

            if (post is null)
            {
                files.Dispose();
            }
            else
            {
                post(files.Dispose);
            }
        }
    }
}
