using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Domain;
using Yanki.Identity.Directory.Ldap;

namespace Yanki.Identity.Directory;

/// <summary>What one sync run did.</summary>
internal enum SyncRunOutcome
{
    /// <summary>The directory was read and applied (possibly with per-user errors in the report).</summary>
    Completed,

    /// <summary>Another node holds the source's leader lock and is syncing it.</summary>
    Skipped,

    /// <summary>The source does not exist, is not Active Directory, or is disabled.</summary>
    NotSyncable,

    /// <summary>The stored configuration cannot be used; retrying does not help. Reported.</summary>
    Misconfigured,
}

/// <summary>
/// One sync of one Active Directory source: leader lock, paged read, plan, apply, report, revoke.
/// </summary>
/// <remarks>
/// <para>The leader lock is a session-owned <c>sp_getapplock</c> per source on a dedicated connection,
/// held for the whole run, so at most one node syncs a source at a time even though every node runs
/// the worker (roles are not gated before M2). The directory is read without any SQL lock; only the
/// short apply phase takes the home domain's write lock.</para>
/// <para>A read that fails part way changes nothing: the apply runs only on a complete read, so a
/// directory outage never disables anyone.</para>
/// </remarks>
internal sealed partial class DirectorySyncer(
    DirectoryStore store,
    DirectoryConnections connections,
    DirectorySessionRevocation revocation,
    TimeProvider timeProvider,
    IOptions<DirectoryOptions> options,
    ILogger<DirectorySyncer> logger)
{
    private readonly DirectoryOptions _options = options.Value;

    /// <summary>Syncs <paramref name="sourceId"/>.</summary>
    /// <exception cref="LdapOperationException">The directory could not be read (reported; retry later).</exception>
    public async Task<SyncRunOutcome> RunAsync(Guid sourceId, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(_options.SyncTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        CancellationToken ct = linked.Token;

        string resource = DirectoryStore.SyncLockResource(sourceId);
        await using SqlConnection lockConnection = await store.OpenAsync(ct);
        if (!await SqlAppLock.TryAcquireSessionLockAsync(lockConnection, resource, TimeSpan.Zero, ct))
        {
            LogSkipped(logger, sourceId);
            return SyncRunOutcome.Skipped;
        }

        try
        {
            return await RunLockedAsync(sourceId, ct);
        }
        finally
        {
            try
            {
                await SqlAppLock.ReleaseSessionLockAsync(lockConnection, resource);
            }
            catch (SqlException ex)
            {
                // Released anyway when the physical connection is reset or closed.
                LogReleaseFailed(logger, ex, sourceId);
            }
        }
    }

    private async Task<SyncRunOutcome> RunLockedAsync(Guid sourceId, CancellationToken ct)
    {
        DirectorySource? source = await store.GetSourceAsync(sourceId, ct);
        if (source is not { Kind: IdentitySourceKind.ActiveDirectory, Enabled: true })
        {
            return SyncRunOutcome.NotSyncable;
        }

        DateTime startedAt = timeProvider.GetUtcNow().UtcDateTime;
        long started = timeProvider.GetTimestamp();

        ActiveDirectorySourceConfig config;
        try
        {
            config = ActiveDirectorySourceConfig.Parse(source.Config);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            LogMisconfigured(logger, sourceId);
            await store.WriteReportAsync(sourceId, DirectorySyncReport.ForFailure(startedAt, Elapsed(started), "The stored configuration is invalid."), ct);
            return SyncRunOutcome.Misconfigured;
        }

        List<DirectoryAccount> accounts;
        HashSet<Guid> admins;
        int skipped;
        int withoutExpiry;
        try
        {
            await using ILdapConnection connection = await connections.ConnectForSyncAsync(config, ct);
            admins = await DirectoryAccountReader.ReadAdminMembersAsync(connection, config, connections.PageSize, ct);
            (accounts, skipped, withoutExpiry) = await DirectoryAccountReader.ReadAllUsersAsync(connection, config, connections.PageSize, timeProvider, ct);
        }
        catch (LdapOperationException ex)
        {
            LogReadFailed(logger, ex, sourceId, ex.Failure, ex.ResultCode);
            await store.WriteReportAsync(
                sourceId,
                DirectorySyncReport.ForFailure(startedAt, Elapsed(started), $"Directory read failed: {ex.Failure} (LDAP result {ex.ResultCode})."),
                CancellationToken.None);
            throw;
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidOperationException or FormatException)
        {
            // The bind password cannot be decrypted here (key ring, DPAPI-NG group) or is missing.
            LogSecretFailed(logger, sourceId);
            await store.WriteReportAsync(
                sourceId,
                DirectorySyncReport.ForFailure(startedAt, Elapsed(started), "The bind account's password cannot be decrypted on this node (see 'yanki doctor keyring')."),
                CancellationToken.None);
            throw;
        }

        if (withoutExpiry > 0)
        {
            LogExpiryNotRead(logger, sourceId, withoutExpiry);
        }

        ApplyResult result;
        try
        {
            // startedAt was taken before the read: rows a sign-in refresh writes while the read runs are newer.
            result = await store.ApplyAsync(
                source,
                accounts,
                admins,
                fullSync: true,
                plan => DirectorySyncReport.ForPlan(plan, startedAt, Elapsed(started), admins.Count, skipped, withoutExpiry, _options.ReportErrorLimit),
                startedAt,
                ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogApplyFailed(logger, ex, sourceId);
            await WriteFailureReportAsync(sourceId, startedAt, started, "Applying the directory read to the database failed; nothing was changed.");
            throw;
        }

        SyncPlan applied = result.Plan;
        long elapsedMs = (long)Elapsed(started).TotalMilliseconds;
        LogCompleted(logger, sourceId, applied.Seen, applied.Inserts.Count, applied.Updates.Count, applied.Disabled, applied.Errors.Count, elapsedMs);

        int revoked;
        try
        {
            revoked = await revocation.RevokeAsync(await store.UsersWithLiveSessionsAsync(sourceId, ct), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogApplyFailed(logger, ex, sourceId);
            await WriteFailureReportAsync(
                sourceId, startedAt, started, "The users were updated, but revoking the sessions of disabled users failed; the next run retries it.");
            throw;
        }

        if (revoked > 0)
        {
            LogRevoked(logger, sourceId, revoked);
        }

        return SyncRunOutcome.Completed;
    }

    /// <summary>Writes a failed report; a failure to write it is logged, never hides the original error.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The caller rethrows the original failure; the report is best effort on top of it.")]
    private async Task WriteFailureReportAsync(Guid sourceId, DateTime startedAt, long started, string failure)
    {
        try
        {
            await store.WriteReportAsync(sourceId, DirectorySyncReport.ForFailure(startedAt, Elapsed(started), failure), CancellationToken.None);
        }
        catch (Exception ex)
        {
            LogReportFailed(logger, ex, sourceId);
        }
    }

    private TimeSpan Elapsed(long started) => timeProvider.GetElapsedTime(started);

    [LoggerMessage(EventId = 4101, Level = LogLevel.Debug, Message = "Directory sync of source {SourceId} skipped: another node holds its lock.")]
    private static partial void LogSkipped(ILogger logger, Guid sourceId);

    [LoggerMessage(EventId = 4102, Level = LogLevel.Error, Message = "Directory sync of source {SourceId}: the stored configuration is invalid.")]
    private static partial void LogMisconfigured(ILogger logger, Guid sourceId);

    [LoggerMessage(EventId = 4103, Level = LogLevel.Warning, Message = "Directory sync of source {SourceId}: reading the directory failed ({Failure}, LDAP result {ResultCode}); nothing was changed.")]
    private static partial void LogReadFailed(ILogger logger, Exception exception, Guid sourceId, LdapFailure failure, int resultCode);

    [LoggerMessage(EventId = 4104, Level = LogLevel.Error, Message = "Directory sync of source {SourceId}: the bind account's password cannot be decrypted on this node.")]
    private static partial void LogSecretFailed(ILogger logger, Guid sourceId);

    [LoggerMessage(
        EventId = 4105,
        Level = LogLevel.Information,
        Message = "Directory sync of source {SourceId}: {Seen} seen, {Created} created, {Updated} updated, {Disabled} disabled, {Errors} errors in {ElapsedMs} ms.")]
    private static partial void LogCompleted(ILogger logger, Guid sourceId, int seen, int created, int updated, int disabled, int errors, long elapsedMs);

    [LoggerMessage(EventId = 4107, Level = LogLevel.Warning, Message = "Directory sync of source {SourceId}: releasing the leader lock failed.")]
    private static partial void LogReleaseFailed(ILogger logger, Exception exception, Guid sourceId);

    [LoggerMessage(EventId = 4108, Level = LogLevel.Error, Message = "Directory sync of source {SourceId}: applying the read or revoking sessions failed.")]
    private static partial void LogApplyFailed(ILogger logger, Exception exception, Guid sourceId);

    [LoggerMessage(EventId = 4109, Level = LogLevel.Error, Message = "Directory sync of source {SourceId}: the failed report could not be written.")]
    private static partial void LogReportFailed(ILogger logger, Exception exception, Guid sourceId);

    [LoggerMessage(EventId = 4106, Level = LogLevel.Information, Message = "Directory sync of source {SourceId}: revoked {Revoked} session(s) of disabled users.")]
    private static partial void LogRevoked(ILogger logger, Guid sourceId, int revoked);

    [LoggerMessage(
        EventId = 4110,
        Level = LogLevel.Warning,
        Message = "Directory sync of source {SourceId}: {Count} account(s) came without accountExpires (a global catalog does not hold it), so an expired account among them stays active until it is disabled.")]
    private static partial void LogExpiryNotRead(ILogger logger, Guid sourceId, int count);
}
