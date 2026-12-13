using System.Data.Common;
using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Identity.SignIn.Ldap;

namespace Yanki.Identity.SignIn.Negotiate;

/// <summary>
/// <c>POST /api/v1/auth/negotiate</c>: Windows integrated sign-in. The only place in Yanki that answers
/// with <c>401 WWW-Authenticate: Negotiate</c>. A completed handshake gives the package and the primary
/// SID (<see cref="NegotiatedIdentity"/>); the user comes from <see cref="IDirectoryUserResolver"/> by
/// that SID, never by name, and <see cref="ISignInCompleter"/> issues the session.
/// </summary>
/// <remarks>
/// Negotiate is connection-based and does not work over HTTP/2 (or HTTP/3); the framework handler
/// ignores an <c>Authorization</c> header there. Such a request is reset with <c>HTTP_1_1_REQUIRED</c>
/// (RFC 9113 section 7; <c>H3_VERSION_FALLBACK</c> for HTTP/3), the signal Chromium-based browsers
/// (Edge, WebView2) answer by retrying the request on HTTP/1.1. <c>SocketsHttpHandler</c> does not retry
/// it (nor a 401 over HTTP/2): scripted .NET and PowerShell clients call this endpoint with HTTP/1.1,
/// which is their default. Kestrel keeps serving <c>Http1AndHttp2</c>; only this endpoint downgrades.
/// </remarks>
internal static partial class NegotiateSignInEndpoint
{
    /// <summary>Route below <see cref="IdentityEndpointRouteBuilderExtensions.AuthRoutePrefix"/>.</summary>
    public const string Route = "/negotiate";

    /// <summary>Full path of the endpoint; the only path the Negotiate handler acts on.</summary>
    public const string Path = IdentityEndpointRouteBuilderExtensions.AuthRoutePrefix + Route;

    /// <summary>HTTP/2 error code <c>HTTP_1_1_REQUIRED</c>.</summary>
    internal const int Http2Http11Required = 0xd;

    /// <summary>HTTP/3 error code <c>H3_VERSION_FALLBACK</c>.</summary>
    internal const int Http3VersionFallback = 0x110;

    public static async Task<IResult> HandleAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        IServiceProvider services = context.RequestServices;
        NegotiateSignInOptions options = services.GetRequiredService<IOptions<NegotiateSignInOptions>>().Value;
        if (!options.Enabled)
        {
            return Results.NotFound();
        }

        ILogger logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(NegotiateSignInEndpoint).FullName!);

        bool http2 = HttpProtocol.IsHttp2(context.Request.Protocol);
        if (http2 || HttpProtocol.IsHttp3(context.Request.Protocol))
        {
            LogDowngrade(logger, context.Request.Protocol);
            if (context.Features.Get<IHttpResetFeature>() is { } reset)
            {
                reset.Reset(http2 ? Http2Http11Required : Http3VersionFallback);
                return Results.Empty;
            }

            return Results.StatusCode(StatusCodes.Status505HttpVersionNotsupported);
        }

        AuthenticateResult authentication = await context.AuthenticateAsync(IdentityAuthenticationSchemes.Negotiate);
        if (!authentication.Succeeded)
        {
            // No (or no complete) Negotiate credential yet: the challenge, here and nowhere else.
            return Results.Challenge(properties: null, authenticationSchemes: [IdentityAuthenticationSchemes.Negotiate]);
        }

        CancellationToken cancellationToken = context.RequestAborted;
        var audit = services.GetRequiredService<ISignInAuditLog>();
        IPAddress? client = SignInClient.Address(context);
        NegotiatedIdentity identity = NegotiatedIdentity.From(authentication.Principal);

        try
        {
            if (identity.Method == SessionAuthMethod.Unknown)
            {
                return await RefuseAsync(audit, logger, new SignInAuditEntry(SignInAuditActions.NegotiateRefused, "unknown_package", client), identity, cancellationToken);
            }

            // With NTLM off, SignInPathNegotiateHandler refuses an NTLM token before SSPI; this is the
            // check on what the handshake actually produced.
            if (identity.Method == SessionAuthMethod.Ntlm && !options.AllowNtlm)
            {
                return await RefuseAsync(
                    audit,
                    logger,
                    new SignInAuditEntry(SignInAuditActions.NegotiateRefused, "ntlm_not_allowed", client, Method: identity.Method),
                    identity,
                    cancellationToken);
            }

            if (identity.Sid is not { } sid)
            {
                return await RefuseAsync(
                    audit,
                    logger,
                    new SignInAuditEntry(SignInAuditActions.NegotiateRefused, "no_sid", client, Method: identity.Method),
                    identity,
                    cancellationToken);
            }

            IDirectoryUserResolver? resolver = services.GetService<IDirectoryUserResolver>();
            ISignInCompleter? completer = services.GetService<ISignInCompleter>();
            if (resolver is null || completer is null)
            {
                LogNotConfigured(logger, resolver is null ? nameof(IDirectoryUserResolver) : nameof(ISignInCompleter));
                return SignInResponses.Unavailable;
            }

            (bool available, DirectoryUser? user) = await ResolveAsync(resolver, sid, logger, cancellationToken);
            if (!available)
            {
                await audit.AppendAsync(
                    new SignInAuditEntry(SignInAuditActions.NegotiateError, "directory_error", client, Method: identity.Method),
                    cancellationToken);
                return SignInResponses.Unavailable;
            }

            if (user is null)
            {
                return await RefuseAsync(
                    audit,
                    logger,
                    new SignInAuditEntry(SignInAuditActions.NegotiateRefused, "unknown_user", client, Method: identity.Method, Sid: sid),
                    identity,
                    cancellationToken);
            }


            if (user.State != UserState.Active)
            {
                return await RefuseAsync(
                    audit,
                    logger,
                    new SignInAuditEntry(
                        SignInAuditActions.NegotiateRefused,
                        "user_not_active",
                        client,
                        UserId: user.UserId,
                        TargetType: SignInAuditTargets.User,
                        TargetId: user.UserId.ToString("D"),
                        IdentitySourceId: user.IdentitySourceId,
                        Method: identity.Method),
                    identity,
                    cancellationToken);
            }

            // From here on the client's abort is not listened to: a session that is issued has its row.
            IResult completed = await completer.CompleteAsync(context, user, identity.Method, CancellationToken.None);
            await audit.AppendAsync(
                new SignInAuditEntry(
                    SignInAuditActions.NegotiateSucceeded,
                    "succeeded",
                    client,
                    UserId: user.UserId,
                    TargetType: SignInAuditTargets.User,
                    TargetId: user.UserId.ToString("D"),
                    IdentitySourceId: user.IdentitySourceId,
                    Method: identity.Method),
                CancellationToken.None);
            LogSucceeded(logger, identity.Method, user.UserId);
            return completed;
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
        Justification = "Any resolver failure other than cancellation is a temporarily unavailable directory; its message is never surfaced.")]
    private static async Task<(bool Available, DirectoryUser? User)> ResolveAsync(IDirectoryUserResolver resolver, string sid, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            return (true, await resolver.FindBySidAsync(sid, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 503 either way (fail closed). An exception of the directory, SQL, a time-out or a cancellation
            // (DependencyFailures) is logged at Warning by its type only; any other is a defect of ours and is logged at
            // Error with its type and stack trace, never its message (m4-closing-debts, D1).
            string exceptionType = ex.GetType().Name;
            bool expected = DependencyFailures.IsExpectedFromDirectory(ex);
            LogLevel level = DependencyFailures.LevelOf(expected);
            Exception? logged = expected ? null : DependencyFailures.WithoutMessages(ex);
            LogDirectoryUnavailable(logger, level, exceptionType, logged);
            return (false, null);
        }
    }

    private static async Task<IResult> RefuseAsync(
        ISignInAuditLog audit,
        ILogger logger,
        SignInAuditEntry entry,
        NegotiatedIdentity identity,
        CancellationToken cancellationToken)
    {
        await audit.AppendAsync(entry, cancellationToken);
        if (entry.Outcome == "ntlm_not_allowed")
        {
            LogNtlmRefused(logger);
        }
        else
        {
            LogRefused(logger, entry.Outcome, identity.Package ?? "none", entry.UserId);
        }

        return SignInResponses.Refused;
    }

    [LoggerMessage(EventId = 2411, Level = LogLevel.Information, Message = "Negotiate sign-in succeeded with {Method} for user {UserId}.")]
    private static partial void LogSucceeded(ILogger logger, SessionAuthMethod method, Guid userId);

    [LoggerMessage(EventId = 2412, Level = LogLevel.Warning,
        Message = "Negotiate sign-in with NTLM refused: NTLM is not allowed (Yanki:Identity:Negotiate:AllowNtlm). The client did not get a Kerberos ticket for this node's SPN.")]
    internal static partial void LogNtlmRefused(ILogger logger);

    [LoggerMessage(EventId = 2413, Level = LogLevel.Information, Message = "Negotiate sign-in refused: {Outcome} (package {Package}, user {UserId}).")]
    private static partial void LogRefused(ILogger logger, string outcome, string package, Guid? userId);

    [LoggerMessage(EventId = 2414, Level = LogLevel.Debug, Message = "Negotiate sign-in over {Protocol}: asking the client to retry on HTTP/1.1.")]
    private static partial void LogDowngrade(ILogger logger, string protocol);

    /// <summary>Warning for the directory's own failures, Error (type and stack trace, no message) for an unexpected one (D1).</summary>
    [LoggerMessage(EventId = 2415, Message = "Negotiate sign-in could not resolve the user ({ExceptionType}).")]
    private static partial void LogDirectoryUnavailable(ILogger logger, LogLevel level, string exceptionType, Exception? exception);

    [LoggerMessage(EventId = 2416, Level = LogLevel.Error, Message = "Negotiate sign-in is not available: {Service} is not registered.")]
    private static partial void LogNotConfigured(ILogger logger, string service);

    [LoggerMessage(EventId = 2417, Level = LogLevel.Warning, Message = "Negotiate sign-in could not reach SQL ({ExceptionType}).")]
    private static partial void LogDatabaseUnavailable(ILogger logger, string exceptionType);
}
