using System.Globalization;
using System.Text.Json;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Identity;

namespace Yanki.Identity.Directory;

/// <summary>
/// <see cref="IDirectorySyncTrigger"/>: one <c>ad-sync</c> job per source in the <c>jobs</c> queue, deduplicated
/// on the source, which the scheduler also uses. A manual trigger while a sync is pending or running
/// returns that job.
/// </summary>
internal sealed class DirectorySyncTrigger(DirectoryStore store, IJobQueue jobs) : IDirectorySyncTrigger
{
    /// <summary><c>jobs.type</c> of a directory sync.</summary>
    public const string JobType = "ad-sync";

    public async ValueTask<Guid> RequestSyncAsync(Guid identitySourceId, CancellationToken cancellationToken)
    {
        DirectorySource? source = await store.GetSourceAsync(identitySourceId, cancellationToken);
        if (source is not { Kind: IdentitySourceKind.ActiveDirectory, Enabled: true })
        {
            throw new KeyNotFoundException("No enabled Active Directory source with that id exists.");
        }

        return await EnqueueAsync(jobs, identitySourceId, cancellationToken);
    }

    /// <summary>Enqueues (or finds) the sync job of a source.</summary>
    internal static Task<Guid> EnqueueAsync(IJobQueue jobs, Guid sourceId, CancellationToken cancellationToken) =>
        jobs.EnqueueAsync(JobType, Payload(sourceId), runAt: null, DedupeKey(sourceId), maxAttempts: 3, cancellationToken);

    /// <summary>Single-flight key of a source's sync.</summary>
    internal static string DedupeKey(Guid sourceId) => JobType + ":" + DirectoryStore.TargetId(sourceId);

    internal static string Payload(Guid sourceId) =>
        JsonSerializer.Serialize(new Dictionary<string, string> { ["sourceId"] = DirectoryStore.TargetId(sourceId) });

    /// <summary>The source of a job payload, or null when it is not one this module wrote.</summary>
    internal static Guid? ParsePayload(string payload)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("sourceId", out JsonElement id) &&
                   id.ValueKind == JsonValueKind.String &&
                   Guid.TryParse(id.GetString(), CultureInfo.InvariantCulture, out Guid sourceId)
                ? sourceId
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
