using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Identity.Sessions;
using Yanki.Identity.SignIn.Ldap;

namespace Yanki.Identity.SignIn.Negotiate;

/// <summary>
/// Registration point of the Negotiate sign-in area. Owned by work package <c>m1-signin-windows</c>
/// (<c>docs/m1-plan.md</c> section 3): only that package edits this file and the folder it is in.
/// </summary>
internal static class NegotiateSignInRegistration
{
    /// <summary>
    /// Adds the <see cref="IdentityAuthenticationSchemes.Negotiate"/> scheme (never the default: the challenge
    /// belongs to the sign-in endpoint only). Binds <see cref="IdentityConfigurationSections.Negotiate"/>.
    /// </summary>
    /// <remarks>
    /// <c>AddNegotiate</c> registers the framework's options and post-configuration (which, among other
    /// things, defers to IIS or HTTP.sys when they authenticate themselves); the scheme's handler type is
    /// then swapped for <see cref="SignInPathNegotiateHandler"/>, which only acts on the sign-in path.
    /// Since .NET 7 a lone registered scheme silently becomes the default one; until the sessions area
    /// adds its scheme, Negotiate is alone, so the authentication middleware asks it about every request.
    /// The handler answers "no identity" off the sign-in path, which keeps that harmless without a
    /// process-wide switch.
    /// </remarks>
    public static void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<NegotiateSignInOptions>()
            .Bind(configuration.GetSection(IdentityConfigurationSections.Negotiate))
            .Validate(
                static o => o.MaxFailuresPerClientAddress >= 1,
                $"{IdentityConfigurationSections.Negotiate}:{nameof(NegotiateSignInOptions.MaxFailuresPerClientAddress)} must be at least 1.")
            .Validate(
                static o => o.MaxConcurrentHandshakesPerClientAddress is >= 1 and <= 100,
                $"{IdentityConfigurationSections.Negotiate}:{nameof(NegotiateSignInOptions.MaxConcurrentHandshakesPerClientAddress)} must be between 1 and 100.")
            .Validate(
                static o => o.ClientAddressWindow >= TimeSpan.FromSeconds(1) && o.ClientAddressWindow <= TimeSpan.FromDays(1),
                $"{IdentityConfigurationSections.Negotiate}:{nameof(NegotiateSignInOptions.ClientAddressWindow)} must be between 00:00:01 and 1.00:00:00.")
            .ValidateOnStart();

        // Sign-in is one request: nothing is kept on the connection once it is answered. With the
        // framework default (PersistNtlmCredentials = true) a later request without a header on the
        // same connection, which a proxy may pool for another user, would carry the first user's identity.
        services.AddAuthentication().AddNegotiate(IdentityAuthenticationSchemes.Negotiate, static options =>
        {
            options.PersistNtlmCredentials = false;
            options.PersistKerberosCredentials = false;
        });
        services.Configure<AuthenticationOptions>(static options =>
            options.SchemeMap[IdentityAuthenticationSchemes.Negotiate].HandlerType = typeof(SignInPathNegotiateHandler));
        services.TryAddTransient<SignInPathNegotiateHandler>();

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<NegotiateSignInThrottle>();
        services.TryAddSingleton<ISignInAuditLog, SqlSignInAuditLog>();
    }

    /// <summary>
    /// Maps <c>/api/v1/auth/negotiate</c>.
    /// </summary>
    public static void MapEndpoints(RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);

        // Cast to a Func so the Delegate overload (which executes the returned IResult) is chosen over
        // RequestDelegate.
        group.MapPost(NegotiateSignInEndpoint.Route, (Func<HttpContext, Task<IResult>>)NegotiateSignInEndpoint.HandleAsync)
            .WithName("SignInNegotiate")
            .WithTags("auth")
            .WithSummary("Signs in with Windows integrated authentication (Kerberos; NTLM only when configured). HTTP/1.1 only.")
            .WithDescription(
                "Send X-Yanki-Session-Delivery: bearer to receive the token in the body; without it the token is set " +
                "as the session cookie only. The 401 carries the Negotiate challenge.")
            .Produces<SignInResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status505HttpVersionNotsupported);
    }
}
