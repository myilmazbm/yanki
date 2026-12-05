namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// M4 (docs/protocol.md "Düzey 4 (T14)"): the two file values a node announcing level 4 puts into
/// <c>Welcome.limits</c>: the file limit and whether a file that was not scanned may be downloaded (K5).
/// </summary>
/// <param name="MaxFileBytes">The policy's file limit in bytes (1 to 128 MiB).</param>
/// <param name="UnscannedDownloadAllowed">K5: the administrator lets files in the "not scanned" state be downloaded.</param>
public sealed record WelcomeFileLimits(long MaxFileBytes, bool UnscannedDownloadAllowed);

/// <summary>
/// M4: where the hub reads the file policy it announces in <c>Welcome</c> (the file module's policy reader behind a
/// cache; implemented outside Realtime, which reads no SQL). A host without one announces the contract's defaults.
/// </summary>
public interface IWelcomeFileLimits
{
    /// <summary>
    /// The values to announce. Completes synchronously from the cache whenever one has been read (a stale value is
    /// returned at once while a refresh runs in the background), so a handshake waits for SQL at most once per process.
    /// Never fails: a failed read answers the last values, or the contract's defaults before the first read.
    /// </summary>
    ValueTask<WelcomeFileLimits> GetAsync(CancellationToken cancellationToken);
}
