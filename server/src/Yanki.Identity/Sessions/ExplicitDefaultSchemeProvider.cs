using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Yanki.Identity.Sessions;

/// <summary>
/// The framework's scheme provider without its implicit default: when exactly one scheme is
/// registered (today <see cref="IdentityAuthenticationSchemes.Session"/>), ASP.NET Core makes it the
/// default, and <c>UseAuthentication</c> would then run the session handler on every request,
/// <c>/ws</c> upgrades and health probes included. Here a default exists only when configuration sets
/// one explicitly, and Yanki never does (<c>docs/identity.md</c>): endpoints ask for a session with
/// <c>RequireSession()</c>.
/// </summary>
/// <remarks>
/// The framework's own switch (<c>Microsoft.AspNetCore.Authentication.SuppressAutoDefaultScheme</c>) is
/// process-wide; this keeps the rule inside the host that registers the identity module.
/// </remarks>
internal sealed class ExplicitDefaultSchemeProvider(IOptions<AuthenticationOptions> options) : AuthenticationSchemeProvider(options)
{
    private readonly AuthenticationOptions _options = options.Value;

    public override Task<AuthenticationScheme?> GetDefaultAuthenticateSchemeAsync() =>
        Explicit(_options.DefaultAuthenticateScheme) ? base.GetDefaultAuthenticateSchemeAsync() : None;

    public override Task<AuthenticationScheme?> GetDefaultChallengeSchemeAsync() =>
        Explicit(_options.DefaultChallengeScheme) ? base.GetDefaultChallengeSchemeAsync() : None;

    public override Task<AuthenticationScheme?> GetDefaultForbidSchemeAsync() =>
        Explicit(_options.DefaultForbidScheme ?? _options.DefaultChallengeScheme) ? base.GetDefaultForbidSchemeAsync() : None;

    public override Task<AuthenticationScheme?> GetDefaultSignInSchemeAsync() =>
        Explicit(_options.DefaultSignInScheme) ? base.GetDefaultSignInSchemeAsync() : None;

    public override Task<AuthenticationScheme?> GetDefaultSignOutSchemeAsync() =>
        Explicit(_options.DefaultSignOutScheme ?? _options.DefaultSignInScheme) ? base.GetDefaultSignOutSchemeAsync() : None;

    private static Task<AuthenticationScheme?> None { get; } = Task.FromResult<AuthenticationScheme?>(null);

    private bool Explicit(string? specific) => specific is not null || _options.DefaultScheme is not null;
}
