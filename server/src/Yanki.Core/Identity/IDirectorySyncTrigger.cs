namespace Yanki.Core.Identity;

/// <summary>
/// Requests an out-of-schedule directory sync of one identity source. Implemented by Yanki.Identity
/// <c>Directory</c> (m1-directory), typically by enqueueing a deduplicated job; called by the admin
/// API (m1-admin).
/// </summary>
public interface IDirectorySyncTrigger
{
    /// <summary>
    /// Queues a sync of <paramref name="identitySourceId"/>. While one is already pending or running,
    /// no second one is queued and the existing job's id is returned.
    /// </summary>
    /// <returns>The id of the job that will run the sync.</returns>
    /// <exception cref="KeyNotFoundException">No identity source with that id can be synced.</exception>
    ValueTask<Guid> RequestSyncAsync(Guid identitySourceId, CancellationToken cancellationToken);
}
