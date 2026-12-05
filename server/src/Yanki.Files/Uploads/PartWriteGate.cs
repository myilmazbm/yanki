namespace Yanki.Files.Uploads;

/// <summary>
/// One writer per (upload, part) on this node: a client that resends a part while its first request is still being
/// written on the same node waits for it, then is answered from SQL. Writers of the same part on two nodes are not
/// serialized here (see <see cref="FileUploads"/>: identical bytes are harmless, different bytes end in the check job's
/// "could not be scanned").
/// </summary>
internal sealed class PartWriteGate
{
    private readonly Dictionary<(Guid Upload, int Part), Entry> _entries = [];
    private readonly Lock _lock = new();

    /// <summary>Enters the gate of the part; <c>Waited</c> is true when another writer held it first.</summary>
    public async ValueTask<(IDisposable Release, bool Waited)> EnterAsync(Guid upload, int part, CancellationToken cancellationToken)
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

        bool waited = !entry.Semaphore.Wait(0, CancellationToken.None);
        if (waited)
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

        return (new Releaser(this, upload, part, entry), waited);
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
