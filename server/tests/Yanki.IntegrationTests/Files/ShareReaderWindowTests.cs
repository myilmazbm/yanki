using System.Security.Cryptography;
using Yanki.Core.Files;
using Yanki.Files;
using Yanki.IntegrationTests.Host;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// m4-share-writes fix round: the share reader keeps its last call's bytes as a window and grows its calls while a read
/// continues where the last one ended, up to <see cref="ShareBlobStore.ReadAheadBytes"/> (the lead's D2). What a download
/// (64 KiB copies, a range by seeking) reads must stay the object's bytes, and a sequential read must make about one call
/// per read-ahead.
/// </summary>
public sealed class ShareReaderWindowTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "yanki-tests", "reader-window-" + Guid.NewGuid().ToString("N"));

    public ShareReaderWindowTests() => Directory.CreateDirectory(_root);

    public void Dispose() => RoleHost.DeleteDataDirectory(_root);

    [Fact]
    public async Task Sequential_copies_ranges_and_seeks_read_the_objects_bytes_with_about_one_call_per_read_ahead()
    {
        var counter = new ReadCounter();
        var store = new ShareBlobStore(_root) { Hook = counter };
        string key = BlobKeys.Temporary(Guid.CreateVersion7());
        byte[] content = RandomNumberGenerator.GetBytes((8 << 20) + 12_345);
        await store.CreateTemporaryAsync(key, CancellationToken.None);
        IBlobWriter writer = await store.OpenWriterAsync(key, CancellationToken.None);
        await using (writer)
        {
            await writer.WriteAsync(0, content, CancellationToken.None);
            await writer.FlushAsync(CancellationToken.None);
        }

        Stream stream = await store.OpenReadAsync(key, CancellationToken.None);
        await using (stream)
        {
            // A whole download in 64 KiB copies: the bytes, and about one call per read-ahead (sixteen per MiB without it).
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, 64 * 1024, CancellationToken.None);
            Assert.Equal(content, copy.ToArray());
            int calls = content.Length / ShareBlobStore.ReadAheadBytes;
            Assert.InRange(counter.Reads, calls, calls + 4);

            // Ranges: back into the last window, into the middle of the object, a read shorter than asked at the end.
            foreach ((long at, int count) in new[] { ((long)content.Length - 5_000, 3_000), (3L << 20, 70_000), (100L, 64 * 1024), (101L, 10), (content.Length - 7L, 64 * 1024) })
            {
                stream.Position = at;
                byte[] buffer = new byte[count];
                int read = 0;
                int n;
                while (read < count && (n = await stream.ReadAsync(buffer.AsMemory(read), CancellationToken.None)) > 0)
                {
                    read += n;
                }

                int expected = (int)Math.Min(count, content.Length - at);
                Assert.Equal(expected, read);
                Assert.Equal(content.AsSpan((int)at, expected).ToArray(), buffer.AsSpan(0, read).ToArray());
            }
        }
    }

    private sealed class ReadCounter : ShareCallHook
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public override void Enter(ShareOperation operation, string key)
        {
        }

        public override ValueTask EnterIoAsync(ShareOperation operation, string key)
        {
            if (operation == ShareOperation.Read)
            {
                Interlocked.Increment(ref _reads);
            }

            return ValueTask.CompletedTask;
        }
    }
}
