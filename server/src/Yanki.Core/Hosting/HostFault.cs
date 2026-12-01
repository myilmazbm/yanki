namespace Yanki.Core.Hosting;

/// <summary>
/// T11: a fault that stops the host from outside a background service's execute task (the mesh loops' guard) marks
/// itself here before it asks the host to stop, so that the exit code monitor ends the process with the failure code
/// and the service manager restarts it, as it does for a failed background service. Singleton, thread-safe; the first
/// fault wins. Without a registered instance a fault still stops the host (and the process then ends with 0).
/// </summary>
public sealed class HostFault
{
    private string? _source;

    /// <summary>The first fault's source (a fixed name such as <c>mesh.membership</c>, never an id); null when none.</summary>
    public string? Source => Volatile.Read(ref _source);

    /// <summary>Whether a fault was raised.</summary>
    public bool IsRaised => Source is not null;

    /// <summary>Records a fault (the first one is kept). Call before stopping the host.</summary>
    /// <param name="source">A fixed name of what failed; never an id or a message.</param>
    public void Raise(string source)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        Interlocked.CompareExchange(ref _source, source, null);
    }
}
