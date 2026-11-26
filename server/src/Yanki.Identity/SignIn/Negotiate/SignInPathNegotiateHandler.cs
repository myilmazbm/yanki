using System.Data.Common;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Yanki.Identity.SignIn.Ldap;

namespace Yanki.Identity.SignIn.Negotiate;

/// <summary>
/// The framework's <see cref="NegotiateHandler"/>, confined to the sign-in endpoint. The stock handler is
/// an <see cref="IAuthenticationRequestHandler"/>: <c>UseAuthentication</c> hands it every request, and it
/// runs an SSPI handshake on any request that carries <c>Authorization: Negotiate</c>, whatever the path.
/// Here it does that only for <see cref="NegotiateSignInEndpoint.Path"/>; everywhere else the header is
/// ignored, authenticating yields no identity (the lone scheme becomes the framework's implicit default
/// until the sessions scheme exists) and a challenge is a bare 401, so no other endpoint ever answers
/// with <c>WWW-Authenticate: Negotiate</c>. It also writes the audit row of a
/// handshake that fails inside the handler (the endpoint never sees those).
/// </summary>
internal sealed partial class SignInPathNegotiateHandler(
    IOptionsMonitor<NegotiateOptions> options,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    ISignInAuditLog audit)
    : NegotiateHandler(options, loggerFactory, encoder), IAuthenticationRequestHandler
{
    private const string Prefix = "Negotiate ";

    private readonly ILogger _log = loggerFactory.CreateLogger<SignInPathNegotiateHandler>();

    private bool IsSignInPath => Request.Path.StartsWithSegments(NegotiateSignInEndpoint.Path, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc cref="NegotiateHandler.HandleRequestAsync"/>
    async Task<bool> IAuthenticationRequestHandler.HandleRequestAsync()
    {
        if (!IsSignInPath)
        {
            return false;
        }

        bool carriesToken = false;
        foreach (string? value in Request.Headers.Authorization)
        {
            carriesToken |= value is not null && value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);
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
                await AuditFailureAsync(SignInAuditActions.NegotiateError, "handshake_error");
            }

            throw;
        }

        // The handler answered by itself: either the next leg of a multi-leg handshake (401 with a
        // token in WWW-Authenticate) or a failed one (400, or 401 with a bare challenge).
        if (handled && carriesToken && !IsContinuation(Response))
        {
            await AuditFailureAsync(SignInAuditActions.NegotiateFailed, "handshake_failed");
        }

        return handled;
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
        try
        {
            await audit.AppendAsync(new SignInAuditEntry(action, outcome, SignInClient.Address(Context)), Context.RequestAborted);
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
}
