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
/// Order of the checks: HTTPS, the per-address limit (in memory), the body, an <b>empty password</b>
/// (refused before the name is even parsed, before any SQL and before the directory), the name, the
/// one-at-a-time slot of the name, the cluster-wide failure count of the name (SQL), the bind. Every
/// outcome after the body has been read writes one audit row, except repeats of a rate limit refusal
/// inside the same window. Every credential failure has the same answer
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

    /// <summary>Partition prefix of the address refusals in the audit suppression.</summary>
    private const string AddressPartition = "address:";

    /// <summary>Partition prefix of the name refusals in the audit suppression.</summary>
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
        IDirectoryCredentialVerifier? verifier = services.GetService<IDirectoryCredentialVerifier>();
        ISignInCompleter? completer = services.GetService<ISignInCompleter>();
        if (verifier is null || completer is null)
        {
            LogNotConfigured(logger, verifier is null ? nameof(IDirectoryCredentialVerifier) : nameof(ISignInCompleter));
            return SignInResponses.Unavailable;
        }

        if (!context.Request.IsHttps && !options.AllowInsecureHttp)
        {
            LogPlainHttp(logger);
            return SignInResponses.HttpsRequired;
        }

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
                if (throttle.ShouldAuditRefusal(AddressPartition + addressKey, throttle.AddressWindow))
                {
                    await audit.AppendAsync(new SignInAuditEntry(SignInAuditActions.LdapRefused, "address_rate_limited", client), cancellationToken);
                }

                LogRefused(logger, "address_rate_limited");
                return SignInResponses.TooManyAttempts(context, throttle.AddressWindow);
            }

            LdapSignInRequest? request = await ReadAsync(context, cancellationToken);
            if (request is null)
            {
                return SignInResponses.BadRequest;
            }

            // An empty password is an anonymous (unauthenticated) bind, which a directory reports as
            // success. Refused before anything else looks at the request.
            if (string.IsNullOrEmpty(request.Password))
            {
                string? typedKey = request.UserName is { Length: > 0 and <= LdapSignInName.MaxLength } typed
                    ? LdapSignInName.KeyOf(typed)
                    : null;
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
        Justification = "Any verifier failure other than cancellation is a temporarily unavailable directory; its message is never surfaced.")]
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
        DirectoryCredentialResult result;
        try
        {
            result = await verifier.VerifyAsync(name.UserPrincipalName, password, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Only the type: a directory exception message can carry the DN or the name.
            await audit.AppendAsync(Entry(SignInAuditActions.LdapError, "directory_error", name, client), cancellationToken);
            LogDirectoryUnavailable(logger, "directory_error", ex.GetType().Name);
            return SignInResponses.Unavailable;
        }

        if (result.Status == DirectoryCredentialStatus.SourceUnavailable)
        {
            await audit.AppendAsync(Entry(SignInAuditActions.LdapError, "source_unavailable", name, client, result.IdentitySourceId), cancellationToken);
            LogDirectoryUnavailable(logger, "source_unavailable", null);
            return SignInResponses.Unavailable;
        }

        if (result.Status == DirectoryCredentialStatus.Verified && result.User is { State: UserState.Active } user)
        {
            IResult completed = await completer.CompleteAsync(context, user, SessionAuthMethod.LdapBind, cancellationToken);
            await audit.AppendAsync(
                Entry(SignInAuditActions.LdapSucceeded, "succeeded", name, client, user.IdentitySourceId, user.UserId),
                cancellationToken);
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

        await audit.AppendAsync(
            Entry(SignInAuditActions.LdapFailed, outcome, name, client, result.IdentitySourceId, result.User?.UserId),
            cancellationToken);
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
        if (throttle.ShouldAuditRefusal(NamePartition + outcome + ":" + name.Key, window))
        {
            await audit.AppendAsync(Entry(SignInAuditActions.LdapRefused, outcome, name, client), cancellationToken);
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

    [LoggerMessage(EventId = 2404, Level = LogLevel.Warning, Message = "LDAP sign-in could not verify the credentials: {Outcome} ({ExceptionType}).")]
    private static partial void LogDirectoryUnavailable(ILogger logger, string outcome, string? exceptionType);

    [LoggerMessage(EventId = 2405, Level = LogLevel.Error, Message = "LDAP sign-in is not available: {Service} is not registered.")]
    private static partial void LogNotConfigured(ILogger logger, string service);

    [LoggerMessage(EventId = 2406, Level = LogLevel.Warning,
        Message = "LDAP sign-in over plain HTTP refused. Serve HTTPS, or set Yanki:Server:AllowInsecureHttp for a lab node.")]
    private static partial void LogPlainHttp(ILogger logger);

    [LoggerMessage(EventId = 2407, Level = LogLevel.Warning, Message = "LDAP sign-in could not reach SQL ({ExceptionType}).")]
    private static partial void LogDatabaseUnavailable(ILogger logger, string exceptionType);
}
