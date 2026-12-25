using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Identity.Directory.Ldap;

namespace Yanki.Identity.Directory;

/// <summary>
/// <see cref="IDirectoryCredentialVerifier"/>: the LDAP bind behind the LDAP sign-in endpoint.
/// </summary>
/// <remarks>
/// Rules (docs/m1-plan.md section 4, LDAP): an empty password is refused before anything is contacted
/// (an empty-password bind is an anonymous bind and "succeeds"); the UPN suffix selects one enabled,
/// configured source and only that source's configured servers are contacted; the bind is LDAPS or a
/// signed and sealed Negotiate bind; referrals are not followed; the whole call is bounded by
/// <see cref="DirectoryOptions.SignInTimeout"/>. After a successful bind the account is read on the
/// user's own connection and refreshed like a sync would (K8, K9). The password is never logged or kept.
/// </remarks>
internal sealed partial class DirectoryCredentialVerifier(
    DirectoryStore store,
    DirectoryConnections connections,
    DirectoryRefresher refresher,
    TimeProvider timeProvider,
    IOptions<DirectoryOptions> options,
    ILogger<DirectoryCredentialVerifier> logger) : IDirectoryCredentialVerifier
{
    /// <summary>Longest UPN Active Directory accepts.</summary>
    private const int MaxUpnLength = 1024;

    private readonly DirectoryOptions _options = options.Value;

    public async ValueTask<DirectoryCredentialResult> VerifyAsync(string userPrincipalName, string password, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(password) || SuffixOf(userPrincipalName) is not { } suffix)
        {
            return Result(DirectoryCredentialStatus.InvalidCredentials, null);
        }

        DirectorySource? source = null;
        ActiveDirectorySourceConfig? config = null;
        int matches = 0;
        foreach (DirectorySource candidate in await store.ListActiveDirectorySourcesAsync(enabledOnly: true, cancellationToken))
        {
            ActiveDirectorySourceConfig parsed;
            try
            {
                parsed = ActiveDirectorySourceConfig.Parse(candidate.Config);
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                continue;
            }

            if (parsed.UpnSuffixes.Contains(suffix, StringComparer.Ordinal))
            {
                matches++;
                source = candidate;
                config = parsed;
            }
        }

        if (matches != 1 || source is null || config is null)
        {
            if (matches > 1)
            {
                LogAmbiguousSuffix(logger, matches);
            }

            return Result(DirectoryCredentialStatus.UnknownSource, null);
        }

        using var timeout = new CancellationTokenSource(_options.SignInTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        DirectoryAccount? account;
        bool isAdmin;
        try
        {
            await using ILdapConnection connection = await connections.ConnectAsUserAsync(config, userPrincipalName, password, linked.Token);
            account = await DirectoryAccountReader.FindUserAsync(connection, config, DirectoryAccountReader.ByUpn(userPrincipalName), timeProvider, linked.Token);
            isAdmin = account is { Disabled: false } &&
                      await DirectoryAccountReader.IsAdminAsync(connection, config, account.ObjectGuid, linked.Token);
        }
        catch (LdapOperationException ex)
        {
            if (ex.Failure is LdapFailure.Unavailable or LdapFailure.Refused)
            {
                LogBindUnavailable(logger, source.Id, ex.Failure, ex.ResultCode);
            }

            return Result(ex.Failure switch
            {
                LdapFailure.InvalidCredentials => DirectoryCredentialStatus.InvalidCredentials,
                LdapFailure.AccountDisabled => DirectoryCredentialStatus.AccountDisabled,
                LdapFailure.AccountLocked => DirectoryCredentialStatus.AccountLocked,
                LdapFailure.PasswordExpired => DirectoryCredentialStatus.PasswordExpired,
                _ => DirectoryCredentialStatus.SourceUnavailable,
            }, source.Id);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            LogBindUnavailable(logger, source.Id, LdapFailure.Unavailable, 0);
            return Result(DirectoryCredentialStatus.SourceUnavailable, source.Id);
        }

        if (account is null)
        {
            // Bound, but the account is outside the source's base DN or filter: not a Yanki user.
            return Result(DirectoryCredentialStatus.InvalidCredentials, source.Id);
        }

        if (account.Disabled)
        {
            return Result(DirectoryCredentialStatus.AccountDisabled, source.Id);
        }

        UserRow? row;
        try
        {
            row = await refresher.ApplyAsync(source, account, isAdmin, linked.Token);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && (timeout.IsCancellationRequested || ex is OperationCanceledException or TimeoutException))
        {
            // The sign-in's own limit ran out while waiting for the database. Checked on the timer, not
            // only on the exception type: SqlClient reports a command cancelled mid-flight (the write
            // lock's sp_getapplock, a read) as a SqlException, not as an OperationCanceledException.
            LogBindUnavailable(logger, source.Id, LdapFailure.Unavailable, 0);
            return Result(DirectoryCredentialStatus.SourceUnavailable, source.Id);
        }

        if (row is null)
        {
            return Result(DirectoryCredentialStatus.InvalidCredentials, source.Id);
        }

        return row.State == UserState.Active
            ? new DirectoryCredentialResult(DirectoryCredentialStatus.Verified, row.ToDirectoryUser(), source.Id)
            : Result(DirectoryCredentialStatus.AccountDisabled, source.Id);
    }

    /// <summary>The lower-cased suffix of a well-formed <c>user@suffix</c>, otherwise null.</summary>
    internal static string? SuffixOf(string? userPrincipalName)
    {
        if (string.IsNullOrWhiteSpace(userPrincipalName) || userPrincipalName.Length > MaxUpnLength ||
            userPrincipalName.Any(char.IsControl))
        {
            return null;
        }

        int at = userPrincipalName.LastIndexOf('@');
        if (at <= 0 || at == userPrincipalName.Length - 1)
        {
            return null;
        }

        string suffix = userPrincipalName[(at + 1)..].ToLowerInvariant();
        return ActiveDirectorySourceConfig.IsDnsName(suffix) ? suffix : null;
    }

    private static DirectoryCredentialResult Result(DirectoryCredentialStatus status, Guid? sourceId) => new(status, null, sourceId);

    [LoggerMessage(EventId = 4151, Level = LogLevel.Error, Message = "An LDAP sign-in suffix matches {Count} enabled sources; it is refused until the configuration is fixed.")]
    private static partial void LogAmbiguousSuffix(ILogger logger, int count);

    [LoggerMessage(EventId = 4152, Level = LogLevel.Warning, Message = "LDAP sign-in against source {SourceId} could not complete: {Failure} (LDAP result {ResultCode}).")]
    private static partial void LogBindUnavailable(ILogger logger, Guid sourceId, LdapFailure failure, int resultCode);
}
