using System.Data.Common;
using System.Net;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Domain;
using Yanki.Core.Identity;

namespace Yanki.Identity.SignIn.Ldap;

/// <summary>
/// <c>POST /api/v1/auth/ldap</c>: user name and password, verified by an LDAP bind against the identity
/// source the UPN suffix selects (<see cref="IDirectoryCredentialVerifier"/>), ended by
/// <see cref="ISignInCompleter"/>. This endpoint never issues a token itself.
/// </summary>
/// <remarks>
/// Order of the checks: the per-address limit (in memory), the configuration, HTTPS, the body, an
/// <b>empty password</b> (refused before the name is even parsed, before any SQL and before the
/// directory), the name, the one-at-a-time slot of the name, the cluster-wide failure count of the
/// name (SQL), the bind. Every attempt writes one audit row; a rate-limit refusal is counted and
/// written with its count (<see cref="SignInRefusalAuditGate"/>). The row of a bind is written as a
/// failure <i>before</i> the bind and changed to the result afterwards, and from the bind on nothing
/// listens to the client's abort, so an attempt that reaches the directory always counts. Every
/// credential failure has the same answer
/// (<see cref="SignInResponses.Failed"/>) and counts the same towards the per-name limit, so neither
/// the answer nor the moment the limit starts tells an unknown user from a wrong password, a disabled
/// or a locked account.
/// </remarks>
internal static partial class LdapSignInEndpoint
{
    /// <summary>Route below <see cref="IdentityEndpointRouteBuilderExtensions.AuthRoutePrefix"/>.</summary>
    public const string Route = "/ldap";

    /// <summary>Largest request body read (bytes).</summary>
    public const int MaxBodyBytes = 8 * 1024;

    /// <summary>Partition prefix of the address refusals in the refusal count.</summary>
    private const string AddressPartition = "address:";

    /// <summary>Partition prefix of the name refusals in the refusal count.</summary>
    private const string NamePartition = "name:";

    public static async Task<IResult> HandleAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        IServiceProvider services = context.RequestServices;
        LdapSignInOptions options = services.GetRequiredService<IOptions<LdapSignInOptions>>().Value;
        if (!options.Enabled)
        {
            return Results.NotFound();
        }

        ILogger logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(LdapSignInEndpoint).FullName!);
        var throttle = services.GetRequiredService<LdapSignInThrottle>();
        var audit = services.GetRequiredService<ISignInAuditLog>();
        CancellationToken cancellationToken = context.RequestAborted;
        IPAddress? client = SignInClient.Address(context);
        string addressKey = SignInClient.Key(client);

        using RateLimitLease addressLease = throttle.AcquireForAddress(addressKey);
        try
        {
            if (!addressLease.IsAcquired)
            {
                if (throttle.CountRefusal(AddressPartition + addressKey, throttle.AddressWindow) is { } count)
                {
                    await audit.AppendAsync(
                        new SignInAuditEntry(
                            SignInAuditActions.LdapRefused,
                            "address_rate_limited",
                            client,
                            Refusals: count.Refusals,
                            PreviousWindowRefusals: count.PreviousWindowRefusals),
                        cancellationToken);
                }

                LogRefused(logger, "address_rate_limited");
                return SignInResponses.TooManyAttempts(context, throttle.AddressWindow);
            }

            IDirectoryCredentialVerifier? verifier = services.GetService<IDirectoryCredentialVerifier>();
            ISignInCompleter? completer = services.GetService<ISignInCompleter>();
            if (verifier is null || completer is null)
            {
                await audit.AppendAsync(new SignInAuditEntry(SignInAuditActions.LdapError, "not_configured", client), cancellationToken);
                LogNotConfigured(logger, verifier is null ? nameof(IDirectoryCredentialVerifier) : nameof(ISignInCompleter));
                return SignInResponses.Unavailable;
            }

            if (!context.Request.IsHttps && !options.AllowInsecureHttp)
            {
                await audit.AppendAsync(new SignInAuditEntry(SignInAuditActions.LdapRefused, "https_required", client), cancellationToken);
                LogPlainHttp(logger);
                return SignInResponses.HttpsRequired;
            }

            LdapSignInRequest? request = await ReadAsync(context, cancellationToken);
            if (request is null)
            {
                await audit.AppendAsync(new SignInAuditEntry(SignInAuditActions.LdapRefused, "bad_request", client), cancellationToken);
                LogRefused(logger, "bad_request");
                return SignInResponses.BadRequest;
            }

            // An empty password is an anonymous (unauthenticated) bind, which a directory reports as
            // success. Refused before anything else looks at the request. The row names the name only
            // when it is a well-formed UPN: whatever else is in the name field may be a password typed
            // into the wrong box, and not even its hash is kept.
            if (string.IsNullOrEmpty(request.Password))
            {
                string? typedKey = LdapSignInName.TryParse(request.UserName, out LdapSignInName? typed) ? typed.Key : null;
                await audit.AppendAsync(
                    new SignInAuditEntry(
                        SignInAuditActions.LdapRefused,
                        "empty_password",
                        client,
                        TargetType: typedKey is null ? null : SignInAuditTargets.SignInName,
                        TargetId: typedKey),
                    cancellationToken);
                LogRefused(logger, "empty_password");
                return SignInResponses.Failed;
            }

            if (!LdapSignInName.TryParse(request.UserName, out LdapSignInName? name))
            {
                await audit.AppendAsync(new SignInAuditEntry(SignInAuditActions.LdapRefused, "invalid_name", client), cancellationToken);
                LogRefused(logger, "invalid_name");
                return SignInResponses.Failed;
            }

            using RateLimitLease nameLease = throttle.AcquireForName(name.Key);
            if (!nameLease.IsAcquired)
            {
                await AuditRateLimitedAsync(throttle, audit, name, client, "concurrent_attempt", options.FailureWindow, cancellationToken);
                LogRefused(logger, "concurrent_attempt");
                return SignInResponses.TooManyAttempts(context, TimeSpan.FromSeconds(1));
            }

            SignInFailureWindow failures = await audit.CountLdapFailuresAsync(name.Key, options.FailureWindow, cancellationToken);
            if (failures.Count >= options.MaxFailuresPerUser)
            {
                await AuditRateLimitedAsync(throttle, audit, name, client, "user_rate_limited", options.FailureWindow, cancellationToken);
                LogRefused(logger, "user_rate_limited");
                DateTime now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
                TimeSpan retryAfter = failures.OldestAt is { } oldest ? oldest + options.FailureWindow - now : options.FailureWindow;
                return SignInResponses.TooManyAttempts(context, retryAfter);
            }

            return await VerifyAsync(context, verifier, completer, audit, logger, name, request.Password, client, cancellationToken);
        }
        catch (DbException ex)
        {
            LogDatabaseUnavailable(logger, ex.GetType().Name);
            return SignInResponses.Unavailable;
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Any verifier failure is a temporarily unavailable directory; its message is never surfaced.")]
    private static async Task<IResult> VerifyAsync(
        HttpContext context,
        IDirectoryCredentialVerifier verifier,
        ISignInCompleter completer,
        ISignInAuditLog audit,
        ILogger logger,
        LdapSignInName name,
        string password,
        IPAddress? client,
        CancellationToken cancellationToken)
    {
        // The attempt counts from before the bind: if its result never comes back (the client went away,
        // the node stopped, SQL failed afterwards) the row stays a failure. Only the request token
        // can stop this write, and then no bind follows.
        Guid attempt = SqlSignInAuditLog.NewId();
        await audit.AppendAsync(Entry(SignInAuditActions.LdapFailed, "pending", name, client) with { Id = attempt }, cancellationToken);

        // From here on the client's abort is not listened to: a bind that went to the directory must be
        // recorded whatever the client does. The verifier bounds the bind with its own timeout (its
        // contract), SQL with the command timeout.
        CancellationToken serverSide = CancellationToken.None;
        DirectoryCredentialResult result;
        try
        {
            result = await verifier.VerifyAsync(name.UserPrincipalName, password, serverSide);
        }
        catch (Exception ex)
        {
            // Whether the directory saw the password is unknown, so the row stays a failure that counts.
            // An exception of the directory, SQL, a time-out or a cancellation (DependencyFailures) is logged at Warning by
            // its type only: a directory exception message can carry the DN or the name. Any other is a defect of ours,
            // answered 503 the same way (fail closed) and logged at Error with its type and stack trace, never its message
            // (the call carried the name and the password; m4-closing-debts, D1).
            await audit.UpdateAsync(Entry(SignInAuditActions.LdapFailed, "directory_error", name, client) with { Id = attempt }, serverSide);
            string exceptionType = ex.GetType().Name;
            bool expected = DependencyFailures.IsExpectedFromDirectory(ex);
            LogLevel level = DependencyFailures.LevelOf(expected);
            Exception? logged = expected ? null : DependencyFailures.WithoutMessages(ex);
            LogDirectoryUnavailable(logger, level, "directory_error", exceptionType, logged);
            return SignInResponses.Unavailable;
        }

        if (result.Status == DirectoryCredentialStatus.SourceUnavailable)
        {
            // The verifier reports that it did not reach the directory: nothing to count.
            await audit.UpdateAsync(Entry(SignInAuditActions.LdapError, "source_unavailable", name, client, result.IdentitySourceId) with { Id = attempt }, serverSide);
            LogDirectoryUnavailable(logger, LogLevel.Warning, "source_unavailable", null, null);
            return SignInResponses.Unavailable;
        }

        if (result.Status == DirectoryCredentialStatus.Verified && result.User is { State: UserState.Active } user)
        {
            // The row says succeeded before the session is issued: a session never exists while its row
            // still counts as a failure. If issuing it fails, the row becomes an error that does not count
            // (the password was right).
            await audit.UpdateAsync(
                Entry(SignInAuditActions.LdapSucceeded, "succeeded", name, client, user.IdentitySourceId, user.UserId) with { Id = attempt },
                serverSide);
            IResult completed;
            try
            {
                completed = await completer.CompleteAsync(context, user, SessionAuthMethod.LdapBind, serverSide);
            }
            catch (Exception ex)
            {
                LogCompleterFailed(logger, ex.GetType().Name);
                try
                {
                    await audit.UpdateAsync(
                        Entry(SignInAuditActions.LdapError, "completer_error", name, client, user.IdentitySourceId, user.UserId) with { Id = attempt },
                        serverSide);
                }
                catch (DbException db)
                {
                    LogDatabaseUnavailable(logger, db.GetType().Name);
                }

                throw;
            }

            LogSucceeded(logger, user.UserId);
            return completed;
        }

        string outcome = result.Status switch
        {
            DirectoryCredentialStatus.Verified => "user_not_active",
            DirectoryCredentialStatus.InvalidCredentials => "invalid_credentials",
            DirectoryCredentialStatus.AccountDisabled => "account_disabled",
            DirectoryCredentialStatus.AccountLocked => "account_locked",
            DirectoryCredentialStatus.PasswordExpired => "password_expired",
            DirectoryCredentialStatus.UnknownSource => "unknown_source",
            _ => "unknown_status",
        };

        await audit.UpdateAsync(
            Entry(SignInAuditActions.LdapFailed, outcome, name, client, result.IdentitySourceId, result.User?.UserId) with { Id = attempt },
            serverSide);
        LogFailed(logger, outcome);
        return SignInResponses.Failed;
    }

    private static async ValueTask AuditRateLimitedAsync(
        LdapSignInThrottle throttle,
        ISignInAuditLog audit,
        LdapSignInName name,
        IPAddress? client,
        string outcome,
        TimeSpan window,
        CancellationToken cancellationToken)
    {
        if (throttle.CountRefusal(NamePartition + outcome + ":" + name.Key, window) is { } count)
        {
            await audit.AppendAsync(
                Entry(SignInAuditActions.LdapRefused, outcome, name, client) with
                {
                    Refusals = count.Refusals,
                    PreviousWindowRefusals = count.PreviousWindowRefusals,
                },
                cancellationToken);
        }
    }

    private static SignInAuditEntry Entry(
        string action,
        string outcome,
        LdapSignInName name,
        IPAddress? client,
        Guid? identitySourceId = null,
        Guid? userId = null) =>
        new(
            action,
            outcome,
            client,
            UserId: userId,
            TargetType: SignInAuditTargets.SignInName,
            TargetId: name.Key,
            IdentitySourceId: identitySourceId,
            Method: SessionAuthMethod.LdapBind);

    /// <summary>The JSON body, or null when it is not a JSON object of at most <see cref="MaxBodyBytes"/>.</summary>
    private static async Task<LdapSignInRequest?> ReadAsync(HttpContext context, CancellationToken cancellationToken)
    {
        HttpRequest request = context.Request;
        if (!request.HasJsonContentType() || request.ContentLength is > MaxBodyBytes)
        {
            return null;
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = MaxBodyBytes;
        }

        try
        {
            return await request.ReadFromJsonAsync<LdapSignInRequest>(cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (BadHttpRequestException)
        {
            return null;
        }
    }

    [LoggerMessage(EventId = 2401, Level = LogLevel.Information, Message = "LDAP sign-in succeeded for user {UserId}.")]
    private static partial void LogSucceeded(ILogger logger, Guid userId);

    [LoggerMessage(EventId = 2402, Level = LogLevel.Information, Message = "LDAP sign-in failed: {Outcome}.")]
    private static partial void LogFailed(ILogger logger, string outcome);

    [LoggerMessage(EventId = 2403, Level = LogLevel.Warning, Message = "LDAP sign-in refused: {Outcome}.")]
    private static partial void LogRefused(ILogger logger, string outcome);

    /// <summary>Warning for the directory's own failures, Error (type and stack trace, no message) for an unexpected one (D1).</summary>
    [LoggerMessage(EventId = 2404, Message = "LDAP sign-in could not verify the credentials: {Outcome} ({ExceptionType}).")]
    private static partial void LogDirectoryUnavailable(ILogger logger, LogLevel level, string outcome, string? exceptionType, Exception? exception);

    [LoggerMessage(EventId = 2405, Level = LogLevel.Error, Message = "LDAP sign-in is not available: {Service} is not registered.")]
    private static partial void LogNotConfigured(ILogger logger, string service);

    [LoggerMessage(EventId = 2406, Level = LogLevel.Warning,
        Message = "LDAP sign-in over plain HTTP refused. Serve HTTPS, or set Yanki:Server:AllowInsecureHttp for a lab node.")]
    private static partial void LogPlainHttp(ILogger logger);

    [LoggerMessage(EventId = 2407, Level = LogLevel.Warning, Message = "LDAP sign-in could not reach SQL ({ExceptionType}).")]
    private static partial void LogDatabaseUnavailable(ILogger logger, string exceptionType);

    [LoggerMessage(EventId = 2408, Level = LogLevel.Error, Message = "LDAP sign-in verified the credentials but the session could not be issued ({ExceptionType}).")]
    private static partial void LogCompleterFailed(ILogger logger, string exceptionType);
}
