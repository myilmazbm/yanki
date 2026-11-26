using System.Data.Common;
using System.Text.Encodings.Web;
using System.Threading.RateLimiting;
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
/// On the sign-in path, before a token reaches SSPI: with NTLM off (K5) a token that is not Kerberos
/// (<see cref="NegotiateToken"/>) gets the endpoint's refusal, and a client address that already has
/// its maximum of legs inside SSPI or has used up its failures (<see cref="NegotiateSignInThrottle"/>)
/// gets 429. None of these reaches SSPI, so none makes a domain controller check a password. A
/// handshake that fails inside SSPI uses up one failure of the address. Each of these writes its audit
/// row here (the endpoint never sees them); the refusals before SSPI are counted
/// (<see cref="SignInRefusalAuditGate"/>).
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

    /// <summary>Partition prefix of the in-flight refusals in the refusal count.</summary>
    private const string ConcurrencyPartition = "negotiate:in_flight:";

    /// <summary>Partition prefix of the NTLM tokens refused before SSPI in the refusal count.</summary>
    private const string NtlmPartition = "negotiate:ntlm:";

    /// <summary>Partition prefix of the unreadable tokens refused before SSPI in the refusal count.</summary>
    private const string UnrecognizedPartition = "negotiate:unrecognized:";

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
        RateLimitLease? inFlight = null;
        if (carriesToken && http1)
        {
            // Refused before SSPI: no domain controller checks anything, so this does not use up the
            // address's failures (a few clients that fall back to NTLM must not block Kerberos for
            // everyone behind their address). Its rows are counted like rate-limit refusals, since such a
            // token costs nothing to send.
            if (!settings.AllowNtlm && ClassifyToken() is not NegotiateTokenKind.Kerberos and var kind)
            {
                bool ntlm = kind == NegotiateTokenKind.Ntlm;
                if (throttle.CountRefusal((ntlm ? NtlmPartition : UnrecognizedPartition) + addressKey) is { } count)
                {
                    await AuditAsync(ntlm
                        ? new SignInAuditEntry(SignInAuditActions.NegotiateRefused, "ntlm_not_allowed", SignInClient.Address(Context), Method: SessionAuthMethod.Ntlm, Refusals: count.Refusals, PreviousWindowRefusals: count.PreviousWindowRefusals)
                        : new SignInAuditEntry(SignInAuditActions.NegotiateFailed, "unrecognized_token", SignInClient.Address(Context), Refusals: count.Refusals, PreviousWindowRefusals: count.PreviousWindowRefusals));
                }

                if (ntlm)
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

            // A failure is only known once its leg returns from SSPI. The lease is taken before the
            // failure check and released only after the failure is recorded, so every leg that enters
            // SSPI has seen the failures of all legs that left before it.
            inFlight = throttle.EnterHandshake(addressKey);
            if (!inFlight.IsAcquired)
            {
                inFlight.Dispose();
                await RefuseRateLimitedAsync("address_concurrency_limited", ConcurrencyPartition + addressKey, TimeSpan.FromSeconds(1));
                return true;
            }

            if (throttle.IsBlocked(addressKey))
            {
                inFlight.Dispose();
                await RefuseRateLimitedAsync("address_rate_limited", AddressPartition + addressKey, throttle.Window);
                return true;
            }
        }

        try
        {
            bool handled;
            try
            {
                handled = await base.HandleRequestAsync();
            }
            catch
            {
                if (carriesToken)
                {
                    RecordFailure();
                    await AuditFailureAsync(SignInAuditActions.NegotiateError, "handshake_error");
                }

                throw;
            }

            // The handler answered by itself: either the next leg of a multi-leg handshake (401 with a
            // token in WWW-Authenticate) or a failed one (400, or 401 with a bare challenge).
            if (handled && carriesToken && !IsContinuation(Response))
            {
                RecordFailure();
                await AuditFailureAsync(SignInAuditActions.NegotiateFailed, "handshake_failed");
            }

            return handled;
        }
        finally
        {
            inFlight?.Dispose();
        }

        void RecordFailure()
        {
            throttle.RecordFailure(addressKey);

            // Recorded: the next leg may enter (the audit write below need not hold the slot).
            inFlight?.Dispose();
            inFlight = null;
        }
    }

    private async Task RefuseRateLimitedAsync(string outcome, string partition, TimeSpan retryAfter)
    {
        if (throttle.CountRefusal(partition) is { } count)
        {
            await AuditAsync(new SignInAuditEntry(
                SignInAuditActions.NegotiateRefused,
                outcome,
                SignInClient.Address(Context),
                Refusals: count.Refusals,
                PreviousWindowRefusals: count.PreviousWindowRefusals));
        }

        LogRateLimited(_log, outcome);
        await SignInResponses.TooManyAttempts(Context, retryAfter).ExecuteAsync(Context);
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

    [LoggerMessage(EventId = 2423, Level = LogLevel.Warning, Message = "Negotiate sign-in refused: {Outcome}.")]
    private static partial void LogRateLimited(ILogger logger, string outcome);
}
