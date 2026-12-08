using System.Runtime.CompilerServices;
using Yanki.Core.Files;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// A real store whose calls can be made to fail the way a file system does (m4-files-av): <see cref="Fault"/> is asked
/// before every call with the operation and the key, and the exception it returns is thrown instead of the call (for
/// example <see cref="Yanki.Files.BlobInfectedException"/>, what <see cref="Yanki.Files.ShareBlobStore"/> raises for
/// ERROR_VIRUS_INFECTED). No antivirus test text is involved: the refusal is the seam's.
/// </summary>
internal sealed class FaultBlobStore(IBlobStore inner) : IBlobStore
{
    /// <summary>The operations <see cref="Fault"/> is asked about.</summary>
    public static class Ops
    {
        public const string Create = "create";
        public const string Writer = "writer";
        public const string Read = "read";
        public const string Info = "info";
        public const string Move = "move";
        public const string Delete = "delete";
    }

    /// <summary>Returns the exception a call of (operation, key) throws, or null to let it through.</summary>
    public Func<string, string, Exception?>? Fault { get; set; }

    public bool IsConfigured => inner.IsConfigured;

    public Task CreateTemporaryAsync(string key, CancellationToken cancellationToken)
    {
        Check(Ops.Create, key);
        return inner.CreateTemporaryAsync(key, cancellationToken);
    }

    public Task<IBlobWriter> OpenWriterAsync(string key, CancellationToken cancellationToken)
    {
        Check(Ops.Writer, key);
        return inner.OpenWriterAsync(key, cancellationToken);
    }

    /// <summary>
    /// Returns the exception the reads of an opened object throw (the open succeeds), or null: a file system that refuses
    /// the content in the middle of a read, after the open, with an untranslated <see cref="IOException"/>.
    /// </summary>
    public Func<string, Exception?>? ReadFault { get; set; }

    /// <summary>How many bytes the reads of <see cref="ReadFault"/> deliver before they fail (0: the first read fails).</summary>
    public long ReadFaultAfterBytes { get; set; }

    public async Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        Check(Ops.Read, key);
        Stream stream = await inner.OpenReadAsync(key, cancellationToken);
        return ReadFault?.Invoke(key) is { } failure ? new FailingStream(stream, failure, ReadFaultAfterBytes) : stream;
    }

    public Task<BlobInfo?> GetInfoAsync(string key, CancellationToken cancellationToken)
    {
        Check(Ops.Info, key);
        return inner.GetInfoAsync(key, cancellationToken);
    }

    public Task<BlobMoveResult> MoveAsync(string sourceKey, string destinationKey, CancellationToken cancellationToken)
    {
        Check(Ops.Move, sourceKey);
        return inner.MoveAsync(sourceKey, destinationKey, cancellationToken);
    }

    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken)
    {
        Check(Ops.Delete, key);
        return inner.DeleteAsync(key, cancellationToken);
    }

    public async IAsyncEnumerable<BlobInfo> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (BlobInfo blob in inner.ListAsync(prefix, cancellationToken))
        {
            yield return blob;
        }
    }

    private void Check(string operation, string key)
    {
        if (Fault?.Invoke(operation, key) is { } failure)
        {
            throw failure;
        }
    }

    /// <summary>The object's own stream until <paramref name="after"/> bytes were read from it, then every read fails.</summary>
    private sealed class FailingStream(Stream inner, Exception failure, long after) : Stream
    {
        private long _delivered;

        public override bool CanRead => true;

        public override bool CanSeek => after > 0 && inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => inner.Position = CanSeek ? value : throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => _delivered < after
            ? Deliver(inner.Read(buffer, offset, (int)Math.Min(count, after - _delivered)))
            : throw failure;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _delivered < after
            ? Deliver(await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, after - _delivered)], cancellationToken))
            : throw failure;

        public override long Seek(long offset, SeekOrigin origin) => CanSeek ? inner.Seek(offset, origin) : throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Deliver(int read)
        {
            _delivered += read;
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
