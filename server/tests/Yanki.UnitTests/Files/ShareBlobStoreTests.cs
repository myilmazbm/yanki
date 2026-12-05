using System.Security.Cryptography;
using Yanki.Core.Files;
using Yanki.Core.Ids;
using Yanki.Files;

namespace Yanki.UnitTests.Files;

/// <summary>
/// The store's rules that a regression would hide (M4 plan T8, files study point 2), over a local folder: writers on
/// separate store instances share one temporary object, a move waits for writers and repeats, a missing root is an
/// outage and never an empty store, and no key a user could steer reaches the file system.
/// </summary>
public sealed class ShareBlobStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "yanki-tests", "blobs-" + Guid.NewGuid().ToString("N"));

    public ShareBlobStoreTests() => Directory.CreateDirectory(_root);

    private static CancellationToken Token => CancellationToken.None;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Two_stores_write_different_ranges_of_one_temporary_object_and_a_third_reads_it_whole()
    {
        // Three instances stand for three nodes: each opens its own handles.
        var first = new ShareBlobStore(_root);
        var second = new ShareBlobStore(_root);
        var reader = new ShareBlobStore(_root);
        string key = BlobKeys.Temporary(UuidV7.Shared.Next());
        const int Part = 1 << 20;
        byte[] content = RandomNumberGenerator.GetBytes((3 * Part) + 12_345);

        await first.CreateTemporaryAsync(key, Token);
        await second.CreateTemporaryAsync(key, Token); // idempotent

        IBlobWriter a = await first.OpenWriterAsync(key, Token);
        IBlobWriter b = await second.OpenWriterAsync(key, Token);
        await using (a)
        await using (b)
        {
            // Both writers open at once, parts out of order (the last one first).
            await Task.WhenAll(
                WriteAsync(a, content, [3, 0], Part),
                WriteAsync(b, content, [1, 2], Part));
            await a.FlushAsync(Token);
            await b.FlushAsync(Token);
        }

        Stream stream = await reader.OpenReadAsync(key, Token);
        await using (stream)
        {
            Assert.Equal(content.Length, stream.Length);
            byte[] hash = await SHA256.HashDataAsync(stream, Token);
            Assert.Equal(SHA256.HashData(content), hash);
        }
    }

    [Fact]
    public async Task A_move_is_refused_while_a_writer_is_open_and_repeats_after_it_succeeded()
    {
        var store = new ShareBlobStore(_root);
        Guid id = UuidV7.Shared.Next();
        string temporary = BlobKeys.Temporary(id);
        string final = BlobKeys.Final(id);
        await store.CreateTemporaryAsync(temporary, Token);

        IBlobWriter writer = await store.OpenWriterAsync(temporary, Token);
        await using (writer)
        {
            await writer.WriteAsync(0, new byte[] { 1, 2, 3 }, Token);

            // No writer shares delete: the move fails ("retry") instead of letting a late write land in the final object.
            await Assert.ThrowsAsync<BlobBusyException>(() => store.MoveAsync(temporary, final, Token));
        }

        Assert.Equal(BlobMoveResult.Moved, await store.MoveAsync(temporary, final, Token));
        Assert.Equal(BlobMoveResult.AlreadyMoved, await store.MoveAsync(temporary, final, Token));
        Assert.Null(await store.GetInfoAsync(temporary, Token));
        Assert.Equal(3, (await store.GetInfoAsync(final, Token))!.Length);
        Assert.Equal([final], await ToListAsync(store.ListAsync(BlobKeys.FinalPrefix, Token)));
    }

    [Fact]
    public async Task A_missing_root_is_an_outage_never_an_empty_store()
    {
        string missing = Path.Combine(_root, "gone");
        var status = new FileShareStatus();
        var store = new ShareBlobStore(missing, status);
        string key = BlobKeys.Temporary(UuidV7.Shared.Next());

        await Assert.ThrowsAsync<BlobStoreUnavailableException>(() => store.GetInfoAsync(key, Token));
        await Assert.ThrowsAsync<BlobStoreUnavailableException>(() => store.DeleteAsync(key, Token));
        await Assert.ThrowsAsync<BlobStoreUnavailableException>(() => ToListAsync(store.ListAsync(BlobKeys.TemporaryPrefix, Token)));
        await Assert.ThrowsAsync<BlobStoreUnavailableException>(() => store.CreateTemporaryAsync(key, Token));

        Assert.False(Directory.Exists(missing)); // the store never creates its root
        Assert.Equal(FileShareState.Unavailable, status.State);
    }

    [Theory]
    [InlineData("tmp/../escape")]
    [InlineData("tmp/..")]
    [InlineData("files/2026/12/..\\..\\x")]
    [InlineData("tmp/Report.pdf")]
    [InlineData("tmp/a b")]
    [InlineData("/tmp/a")]
    [InlineData("tmp//a")]
    [InlineData("tmp/a/")]
    [InlineData("c:/tmp/a")]
    [InlineData("other/a")]
    [InlineData("tmp/.hidden")]
    public async Task A_key_that_did_not_come_from_BlobKeys_never_reaches_the_file_system(string key)
    {
        var store = new ShareBlobStore(_root);

        Assert.False(BlobKeys.IsValid(key));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateTemporaryAsync(key, Token));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    private static async Task WriteAsync(IBlobWriter writer, byte[] content, int[] parts, int partSize)
    {
        foreach (int part in parts)
        {
            int offset = part * partSize;
            int length = Math.Min(partSize, content.Length - offset);
            await writer.WriteAsync(offset, content.AsMemory(offset, length), Token);
        }
    }

    private static async Task<List<string>> ToListAsync(IAsyncEnumerable<BlobInfo> items)
    {
        var keys = new List<string>();
        await foreach (BlobInfo item in items)
        {
            keys.Add(item.Key);
        }

        return keys;
    }
}
