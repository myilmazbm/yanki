using System.Data.Common;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Yanki.Core.Domain;
using Yanki.Identity.SignIn.Ldap;

namespace Yanki.Identity.SignIn.Negotiate;

/// <summary>
/// The framework's <see cref="NegotiateHandler"/>, confined to the sign-in endpoint. The stock handler is
/// an <see cref="IAuthenticationRequestHandler"/>: <c>UseAuthentication</c> hands it every request, and it
/// runs an SSPI handshake on any request that carries <c>Authorization: Negotiate</c>, whatever the path.
/// Here it does that only for <see cref="NegotiateSignInEndpoint.Path"/>; everywhere else the header is
/// ignored, authenticating yields no identity (the lone scheme becomes the framework's implicit default
/// until the sessions scheme exists) and a challenge is a bare 401, so no other endpoint ever answers
/// with <c>WWW-Authenticate: Negotiate</c>.
/// <para>
/// On the sign-in path, before a token reaches SSPI: a client address that has used up its failures
/// (<see cref="NegotiateSignInThrottle"/>) gets 429, and with NTLM off (K5) a token that is not
/// Kerberos (<see cref="NegotiateToken"/>) gets the endpoint's refusal. Neither reaches SSPI, so neither
/// makes a domain controller check a password. A handshake that fails inside SSPI uses up one failure
/// of the address. Each of these writes its audit row here (the endpoint never sees them).
/// </para>
/// </summary>
internal sealed partial class SignInPathNegotiateHandler(
    IOptionsMonitor<NegotiateOptions> options,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    ISignInAuditLog audit,
    IOptions<NegotiateSignInOptions> signInOptions,
    NegotiateSignInThrottle throttle)
    : NegotiateHandler(options, loggerFactory, encoder), IAuthenticationRequestHandler
{
    private const string Prefix = "Negotiate ";

    /// <summary>Partition prefix of the address refusals in the refusal count.</summary>
    private const string AddressPartition = "negotiate:address:";

    private readonly ILogger _log = loggerFactory.CreateLogger<SignInPathNegotiateHandler>();

    private bool IsSignInPath => Request.Path.StartsWithSegments(NegotiateSignInEndpoint.Path, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc cref="NegotiateHandler.HandleRequestAsync"/>
    async Task<bool> IAuthenticationRequestHandler.HandleRequestAsync()
    {
        // Off the sign-in path, and on it while the endpoint is off (it answers 404), no token goes to SSPI.
        NegotiateSignInOptions settings = signInOptions.Value;
        if (!IsSignInPath || !settings.Enabled)
        {
            return false;
        }

        bool carriesToken = false;
        foreach (string? value in Request.Headers.Authorization)
        {
            carriesToken |= value is not null && value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);
        }

        // The framework ignores the header over HTTP/2 and HTTP/3 (the endpoint asks for HTTP/1.1).
        bool http1 = !HttpProtocol.IsHttp2(Request.Protocol) && !HttpProtocol.IsHttp3(Request.Protocol);
        string addressKey = SignInClient.Key(SignInClient.Address(Context));
        if (carriesToken && http1)
        {
            if (throttle.IsBlocked(addressKey))
            {
                if (throttle.CountRefusal(AddressPartition + addressKey) is { } count)
                {
                    await AuditAsync(new SignInAuditEntry(
                        SignInAuditActions.NegotiateRefused,
                        "address_rate_limited",
                        SignInClient.Address(Context),
                        Refusals: count.Refusals,
                        PreviousWindowRefusals: count.PreviousWindowRefusals));
                }

                LogRateLimited(_log);
                await SignInResponses.TooManyAttempts(Context, throttle.Window).ExecuteAsync(Context);
                return true;
            }

            if (!settings.AllowNtlm && ClassifyToken() is not NegotiateTokenKind.Kerberos and var kind)
            {
                throttle.RecordFailure(addressKey);
                await AuditAsync(kind == NegotiateTokenKind.Ntlm
                    ? new SignInAuditEntry(SignInAuditActions.NegotiateRefused, "ntlm_not_allowed", SignInClient.Address(Context), Method: SessionAuthMethod.Ntlm)
                    : new SignInAuditEntry(SignInAuditActions.NegotiateFailed, "unrecognized_token", SignInClient.Address(Context)));
                if (kind == NegotiateTokenKind.Ntlm)
                {
                    NegotiateSignInEndpoint.LogNtlmRefused(_log);
                }
                else
                {
                    LogHandshakeFailed(_log, "unrecognized_token", StatusCodes.Status403Forbidden);
                }

                await SignInResponses.Refused.ExecuteAsync(Context);
                return true;
            }
        }

        bool handled;
        try
        {
            handled = await base.HandleRequestAsync();
        }
        catch
        {
            if (carriesToken)
            {
                throttle.RecordFailure(addressKey);
                await AuditFailureAsync(SignInAuditActions.NegotiateError, "handshake_error");
            }

            throw;
        }

        // The handler answered by itself: either the next leg of a multi-leg handshake (401 with a
        // token in WWW-Authenticate) or a failed one (400, or 401 with a bare challenge).
        if (handled && carriesToken && !IsContinuation(Response))
        {
            throttle.RecordFailure(addressKey);
            await AuditFailureAsync(SignInAuditActions.NegotiateFailed, "handshake_failed");
        }

        return handled;
    }

    /// <summary>The kind of the <c>Authorization: Negotiate</c> token, read the way the framework reads the header.</summary>
    private NegotiateTokenKind ClassifyToken()
    {
        string? header = Request.Headers.Authorization;
        return header is not null && header.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            ? NegotiateToken.Classify(header[Prefix.Length..])
            : NegotiateTokenKind.Unrecognized;
    }

    /// <summary>Outside the sign-in path there is no Negotiate identity, even if something asks for one.</summary>
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
        IsSignInPath ? base.HandleAuthenticateAsync() : Task.FromResult(AuthenticateResult.NoResult());

    /// <summary>
    /// Outside the sign-in path a Negotiate challenge is a bare 401: a <c>WWW-Authenticate: Negotiate</c>
    /// anywhere else would make browsers prompt for a password on ordinary requests.
    /// </summary>
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (IsSignInPath)
        {
            return base.HandleChallengeAsync(properties);
        }

        Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }

    private static bool IsContinuation(HttpResponse response)
    {
        if (response.StatusCode != StatusCodes.Status401Unauthorized)
        {
            return false;
        }

        foreach (string? value in response.Headers[HeaderNames.WWWAuthenticate])
        {
            if (value is not null && value.Length > Prefix.Length && value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private async Task AuditFailureAsync(string action, string outcome)
    {
        LogHandshakeFailed(_log, outcome, Response.StatusCode);
        await AuditAsync(new SignInAuditEntry(action, outcome, SignInClient.Address(Context)));
    }

    private async Task AuditAsync(SignInAuditEntry entry)
    {
        try
        {
            // Not the client's abort token: the attempt is recorded whatever the client does.
            await audit.AppendAsync(entry, CancellationToken.None);
        }
        catch (DbException ex)
        {
            // The handler has already answered; the missing row is logged instead.
            LogAuditUnavailable(_log, ex.GetType().Name);
        }
    }

    [LoggerMessage(EventId = 2421, Level = LogLevel.Information, Message = "Negotiate handshake did not complete: {Outcome} (status {StatusCode}).")]
    private static partial void LogHandshakeFailed(ILogger logger, string outcome, int statusCode);

    [LoggerMessage(EventId = 2422, Level = LogLevel.Warning, Message = "Negotiate handshake failure could not be audited ({ExceptionType}).")]
    private static partial void LogAuditUnavailable(ILogger logger, string exceptionType);

    [LoggerMessage(EventId = 2423, Level = LogLevel.Warning, Message = "Negotiate sign-in refused: address_rate_limited.")]
    private static partial void LogRateLimited(ILogger logger);
}
