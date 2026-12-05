namespace Yanki.Core.Files;

/// <summary>
/// This node's view of the file share (M4 exit criterion 10): kept by a background probe on <c>api</c> and <c>worker</c>
/// nodes and by every store call that finds the share gone. File endpoints ask <see cref="IsAvailable"/> first and answer
/// 503 when it is false; nothing else (chat, sync, search) looks at it, so a share outage is never a chat outage.
/// </summary>
public interface IFileShareStatus
{
    /// <summary>The current state.</summary>
    FileShareState State { get; }

    /// <summary>
    /// False when no share is configured or the share is known to be down. Before the first probe the store is assumed
    /// available (a call to a dead share fails and reports itself).
    /// </summary>
    bool IsAvailable => State is FileShareState.Available or FileShareState.Unknown;

    /// <summary>When the last probe finished, or null before the first.</summary>
    DateTimeOffset? CheckedAt { get; }

    /// <summary>Duration of the last successful probe (write, flush, rename, read, delete).</summary>
    TimeSpan? Latency { get; }

    /// <summary>
    /// Marks the share unavailable at once (a store call found it unreachable). The next successful probe makes it
    /// available again.
    /// </summary>
    void ReportUnavailable();
}

/// <summary>State of the file share as this node sees it.</summary>
public enum FileShareState
{
    /// <summary>Not probed yet.</summary>
    Unknown,

    /// <summary><c>Yanki:Files:ShareUnc</c> is empty: files are off on this node.</summary>
    NotConfigured,

    /// <summary>The last probe succeeded.</summary>
    Available,

    /// <summary>The last probe, or a store call since, failed.</summary>
    Unavailable,
}
