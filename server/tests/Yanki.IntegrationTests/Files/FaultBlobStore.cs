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

    public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        Check(Ops.Read, key);
        return inner.OpenReadAsync(key, cancellationToken);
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
}
