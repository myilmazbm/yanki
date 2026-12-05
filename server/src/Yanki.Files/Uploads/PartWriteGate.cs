namespace Yanki.Files.Uploads;

/// <summary>
/// One writer per (upload, part) on this node: a client that resends a part while its first request is still being
/// written on the same node waits for it. Whoever enters reads the part's row again before writing (the entry is gone
/// once its last user left, so having waited says nothing about whether the part was recorded meanwhile). Writers of
/// the same part on two nodes are not serialized here: a known limit of M4, decided by the lead (see <see cref="FileUploads"/>).
/// </summary>
internal sealed class PartWriteGate
{
    private readonly Dictionary<(Guid Upload, int Part), Entry> _entries = [];
    private readonly Lock _lock = new();

    /// <summary>Enters the gate of the part; disposing the result leaves it.</summary>
    public async ValueTask<IDisposable> EnterAsync(Guid upload, int part, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_lock)
        {
            if (!_entries.TryGetValue((upload, part), out entry!))
            {
                entry = new Entry();
                _entries[(upload, part)] = entry;
            }

            entry.Users++;
        }

        if (!entry.Semaphore.Wait(0, CancellationToken.None))
        {
            try
            {
                await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                Leave(upload, part, entry, release: false);
                throw;
            }
        }

        return new Releaser(this, upload, part, entry);
    }

    private void Leave(Guid upload, int part, Entry entry, bool release)
    {
        if (release)
        {
            entry.Semaphore.Release();
        }

        lock (_lock)
        {
            if (--entry.Users == 0)
            {
                _entries.Remove((upload, part));
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int Users { get; set; }
    }

    private sealed class Releaser(PartWriteGate gate, Guid upload, int part, Entry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                gate.Leave(upload, part, entry, release: true);
            }
        }
    }
}
