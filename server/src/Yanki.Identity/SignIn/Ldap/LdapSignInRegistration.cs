using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Identity.Sessions;

namespace Yanki.Identity.SignIn.Ldap;

/// <summary>
/// Registration point of the LDAP bind sign-in area. Owned by work package <c>m1-signin-windows</c>
/// (<c>docs/m1-plan.md</c> section 3): only that package edits this file and the folder it is in.
/// </summary>
internal static class LdapSignInRegistration
{
    /// <summary>Configuration key the plain-HTTP exception is copied from (the host's insecure lab switch).</summary>
    internal const string AllowInsecureHttpKey = "Yanki:Server:AllowInsecureHttp";

    /// <summary>
    /// Adds the LDAP sign-in services: options, the node-local limits and the sign-in audit log. The rate
    /// limits live in <see cref="LdapSignInThrottle"/> and the audit-backed failure count, not in a
    /// <c>RateLimiterOptions</c> policy: the per-user limit needs the parsed body, and every refusal must
    /// still leave an audit row. Binds <see cref="IdentityConfigurationSections.Ldap"/>.
    /// </summary>
    public static void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        bool allowInsecureHttp = configuration.GetValue(AllowInsecureHttpKey, false);
        services.AddOptions<LdapSignInOptions>()
            .Bind(configuration.GetSection(IdentityConfigurationSections.Ldap))
            .Configure(options => options.AllowInsecureHttp = allowInsecureHttp)
            .Validate(
                static o => o.MaxFailuresPerUser is >= 1 and <= LdapSignInOptions.MaxFailuresPerUserLimit,
                $"{IdentityConfigurationSections.Ldap}:{nameof(LdapSignInOptions.MaxFailuresPerUser)} must be between 1 and {LdapSignInOptions.MaxFailuresPerUserLimit}, and below the domain's lockout threshold.")
            .Validate(
                static o => o.FailureWindow >= TimeSpan.FromMinutes(1) && o.FailureWindow <= TimeSpan.FromDays(1),
                $"{IdentityConfigurationSections.Ldap}:{nameof(LdapSignInOptions.FailureWindow)} must be between 00:01:00 and 1.00:00:00.")
            .Validate(
                static o => o.MaxAttemptsPerClientAddress >= 1,
                $"{IdentityConfigurationSections.Ldap}:{nameof(LdapSignInOptions.MaxAttemptsPerClientAddress)} must be at least 1.")
            .Validate(
                static o => o.ClientAddressWindow >= TimeSpan.FromSeconds(1) && o.ClientAddressWindow <= TimeSpan.FromDays(1),
                $"{IdentityConfigurationSections.Ldap}:{nameof(LdapSignInOptions.ClientAddressWindow)} must be between 00:00:01 and 1.00:00:00.")
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<LdapSignInThrottle>();
        services.TryAddSingleton<ISignInAuditLog, SqlSignInAuditLog>();
    }

    /// <summary>
    /// Maps <c>/api/v1/auth/ldap</c>.
    /// </summary>
    public static void MapEndpoints(RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);

        // Cast to a Func so the Delegate overload (which executes the returned IResult) is chosen over
        // RequestDelegate.
        group.MapPost(LdapSignInEndpoint.Route, (Func<HttpContext, Task<IResult>>)LdapSignInEndpoint.HandleAsync)
            .WithName("SignInLdap")
            .WithTags("auth")
            .WithSummary("Signs in with a user principal name and password (LDAP bind against the user's identity source).")
            .WithDescription(
                "Send X-Yanki-Session-Delivery: bearer to receive the token in the body; without it the token is set " +
                "as the session cookie only. Every credential failure has the same 401 answer.")
            .Accepts<LdapSignInRequest>("application/json")
            .Produces<SignInResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }
}
