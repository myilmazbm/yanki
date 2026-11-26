using Microsoft.Extensions.Logging;
using Yanki.Core.Domain;

namespace Yanki.Identity.Directory;

/// <summary>
/// The single-user refresh of a sign-in: applies one freshly read account with the same rules as the
/// sync (K8 collisions and over-long names are refused, never merged or truncated; K9 admin group), and
/// revokes the user's sessions when the directory says the account is no longer active.
/// </summary>
internal sealed partial class DirectoryRefresher(DirectoryStore store, DirectorySessionRevocation revocation, ILogger<DirectoryRefresher> logger)
{
    /// <summary>The resulting user, or null when the account cannot be provisioned (reported in the log by objectGUID).</summary>
    public async Task<UserRow?> ApplyAsync(DirectorySource source, DirectoryAccount account, bool isAdmin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(account);

        HashSet<Guid> admins = isAdmin ? [account.ObjectGuid] : [];
        ApplyResult result = await store.ApplyAsync(source, [account], admins, fullSync: false, report: null, readStartedAt: null, cancellationToken);
        foreach (SyncError error in result.Plan.Errors)
        {
            LogRefused(logger, source.Id, account.ObjectGuid, DirectorySyncReport.KindName(error.Kind), error.ConflictingUserId);
        }

        UserRow? row = result.Users.GetValueOrDefault(account.ObjectGuid);
        if (row is not null && row.State != UserState.Active)
        {
            await revocation.RevokeAsync([row.Id], cancellationToken);
        }

        return row;
    }

    [LoggerMessage(
        EventId = 4131,
        Level = LogLevel.Warning,
        Message = "Directory account {ObjectGuid} of source {SourceId} was not provisioned or renamed: {Kind} (held by user {ConflictingUserId}).")]
    private static partial void LogRefused(ILogger logger, Guid sourceId, Guid objectGuid, string kind, Guid? conflictingUserId);
}
