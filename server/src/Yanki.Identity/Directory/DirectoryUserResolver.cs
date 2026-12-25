using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Identity.Directory.Ldap;

namespace Yanki.Identity.Directory;

/// <summary>No configured directory could answer, and SQL alone cannot (a temporary failure, not "no such user").</summary>
internal sealed class DirectoryUnavailableException : Exception
{
    public DirectoryUnavailableException()
        : base("No configured directory could be reached to resolve the user.")
    {
    }

    public DirectoryUnavailableException(string message)
        : base(message)
    {
    }

    public DirectoryUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// <see cref="IDirectoryUserResolver"/>: SQL first, then the user's directory, so a sign-in sees the
/// account as it is now (disabled, renamed, admin group) and a new employee works before the next sync.
/// When the directory cannot be reached a known user is still resolved from SQL; an unknown one is a
/// temporary failure.
/// </summary>
internal sealed partial class DirectoryUserResolver(
    DirectoryStore store,
    DirectoryConnections connections,
    DirectoryRefresher refresher,
    DirectorySessionRevocation revocation,
    TimeProvider timeProvider,
    IOptions<DirectoryOptions> options,
    ILogger<DirectoryUserResolver> logger) : IDirectoryUserResolver
{
    private readonly DirectoryOptions _options = options.Value;

    public async ValueTask<DirectoryUser?> FindBySidAsync(string sid, CancellationToken cancellationToken)
    {
        if (SecurityIdentifiers.TryParse(sid) is not { } binary || SecurityIdentifiers.TryFormat(binary) is not { } canonical)
        {
            return null;
        }

        UserRow? row = await store.FindBySidAsync(canonical, cancellationToken);
        IReadOnlyList<DirectorySource> sources;
        if (row is null)
        {
            sources = await store.ListActiveDirectorySourcesAsync(enabledOnly: true, cancellationToken);
        }
        else
        {
            DirectorySource? own = await store.GetSourceAsync(row.IdentitySourceId, cancellationToken);
            if (own is not { Kind: IdentitySourceKind.ActiveDirectory, Enabled: true })
            {
                return row.ToDirectoryUser();
            }

            sources = [own];
        }

        return await ResolveAsync(row, sources, DirectoryAccountReader.BySid(binary), cancellationToken);
    }

    public async ValueTask<DirectoryUser?> FindByExternalIdAsync(Guid identitySourceId, string externalId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(externalId);
        DirectorySource? source = await store.GetSourceAsync(identitySourceId, cancellationToken);
        if (source is null)
        {
            return null;
        }

        if (source.Kind != IdentitySourceKind.ActiveDirectory)
        {
            return (await store.FindByExternalIdAsync(identitySourceId, externalId, cancellationToken))?.ToDirectoryUser();
        }

        if (!Guid.TryParse(externalId, CultureInfo.InvariantCulture, out Guid objectGuid))
        {
            return null;
        }

        UserRow? row = await store.FindByExternalIdAsync(identitySourceId, DirectoryAccount.FormatExternalId(objectGuid), cancellationToken);
        if (!source.Enabled)
        {
            return row?.ToDirectoryUser();
        }

        return await ResolveAsync(row, [source], DirectoryAccountReader.ByObjectGuid(objectGuid), cancellationToken);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Any directory failure falls back to SQL or becomes DirectoryUnavailableException.")]
    private async Task<DirectoryUser?> ResolveAsync(UserRow? row, IReadOnlyList<DirectorySource> sources, LdapFilter match, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(_options.SignInTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        bool unavailable = false;
        bool goneFromOwnSource = false;
        foreach (DirectorySource source in sources)
        {
            DirectoryAccount? account;
            bool isAdmin;
            try
            {
                ActiveDirectorySourceConfig config = ActiveDirectorySourceConfig.Parse(source.Config);
                await using ILdapConnection connection = await connections.ConnectForSyncAsync(config, linked.Token);
                account = await DirectoryAccountReader.FindUserAsync(connection, config, match, timeProvider, linked.Token);
                isAdmin = account is not null && await DirectoryAccountReader.IsAdminAsync(connection, config, account.ObjectGuid, linked.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is LdapOperationException or OperationCanceledException or FormatException or JsonException
                                           or CryptographicException or InvalidOperationException)
            {
                LogDirectoryUnavailable(logger, ex, source.Id);
                unavailable = true;
                continue;
            }

            if (account is null)
            {
                // The user's own directory answered and has no such account (deleted, or moved out of the base DN
                // or filter): not an outage, the account is gone.
                goneFromOwnSource |= row is not null && row.IdentitySourceId == source.Id;
                continue;
            }

            UserRow? refreshed;
            try
            {
                refreshed = await refresher.ApplyAsync(source, account, isAdmin, linked.Token);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && (timeout.IsCancellationRequested || ex is OperationCanceledException or TimeoutException))
            {
                // The sign-in's own limit ran out while waiting for the database. Checked on the timer, not
                // only on the exception type: SqlClient reports a command cancelled mid-flight (the write
                // lock's sp_getapplock, a read) as a SqlException, not as an OperationCanceledException.
                throw new DirectoryUnavailableException("The directory user could not be refreshed in time.", ex);
            }

            return refreshed?.ToDirectoryUser();
        }

        if (row is not null)
        {
            if (goneFromOwnSource)
            {
                // Like a user the sync finds vanished: not active, and its sessions are revoked. The row itself is left
                // to the sync, whose vanish guard protects against a wrong base DN or filter.
                LogGone(logger, row.Id, row.IdentitySourceId);
                await revocation.RevokeAsync([row.Id], cancellationToken);
                return (row.State == UserState.Active ? row with { State = UserState.Disabled } : row).ToDirectoryUser();
            }

            return row.ToDirectoryUser();
        }

        return unavailable ? throw new DirectoryUnavailableException() : null;
    }

    [LoggerMessage(EventId = 4142, Level = LogLevel.Warning, Message = "User {UserId} is no longer in its directory source {SourceId}; resolved as disabled and its sessions are revoked.")]
    private static partial void LogGone(ILogger logger, Guid userId, Guid sourceId);

    [LoggerMessage(EventId = 4141, Level = LogLevel.Warning, Message = "Directory lookup in source {SourceId} failed; falling back to the stored user if there is one.")]
    private static partial void LogDirectoryUnavailable(ILogger logger, Exception exception, Guid sourceId);
}
