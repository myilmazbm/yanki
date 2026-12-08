using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Yanki.Core.Hosting;
using Yanki.Core.Sessions;

namespace Yanki.Identity.Sessions;

/// <summary>
/// Registration point of the sessions area. Owned by work package <c>m1-sessions</c>
/// (<c>docs/m1-plan.md</c> section 3): only that package edits this file and the folder it is in.
/// </summary>
internal static class SessionsRegistration
{
    /// <summary>
    /// The realtime module's switch for development tokens. Read here, not through its options type,
    /// because Identity does not reference Realtime; the host refuses the switch outside Development.
    /// </summary>
    internal const string AllowDevTokensKey = "Yanki:Realtime:AllowDevTokens";

    /// <summary>
    /// Registers the real <c>ISessionAuthenticator</c> (a plain <c>AddSingleton</c>, which wins over the
    /// realtime module's fail-closed and development fallbacks), <c>ISessionIssuer</c>, <c>ISessionRevoker</c>,
    /// the <see cref="IdentityAuthenticationSchemes.Session"/> handler (never the default scheme), <see cref="ISignInCompleter"/>, the revocation poll
    /// with its readiness check (<see cref="SessionEndPollHealthCheck"/>, api nodes) and the expiry sweep. Binds <see cref="IdentityConfigurationSections.Sessions"/>.
    /// </summary>
    public static void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<SessionOptions>()
            .Bind(configuration.GetSection(SessionOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(
                static o => o.AbsoluteLifetimeDays >= o.SlidingLifetimeDays,
                "Yanki:Identity:Sessions:AbsoluteLifetimeDays must not be shorter than SlidingLifetimeDays.")
            .Validate(
                static o => o.CacheTrustWindowMs >= 2 * o.EndPollIntervalMs,
                "Yanki:Identity:Sessions:CacheTrustWindowMs must be at least twice EndPollIntervalMs.")
            .Validate(
                static o => o.EndPollOverlapMs >= 2 * o.EndPollIntervalMs,
                "Yanki:Identity:Sessions:EndPollOverlapMs must be at least twice EndPollIntervalMs.")
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<SqlSessionStore>();
        services.AddMetrics();
        services.TryAddSingleton<SessionLookupMetrics>();
        services.TryAddSingleton(sp => new SessionLookupBatcher(
            sp.GetRequiredService<SqlSessionStore>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<SessionOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<SessionLookupMetrics>()));
        services.TryAddSingleton<SessionCache>();
        services.TryAddSingleton<SessionActivityQueue>();
        services.TryAddSingleton<SessionEndDispatcher>();
        services.TryAddSingleton<SessionCookieOrigins>();

        // The development fallback is whatever the realtime module registered before this call
        // (its dev-token authenticator); only when dev tokens are switched on.
        ServiceDescriptor? previous = configuration.GetValue<bool>(AllowDevTokensKey)
            ? services.LastOrDefault(static d => d.ServiceType == typeof(ISessionAuthenticator) && !d.IsKeyedService)
            : null;
        services.AddSingleton<ISessionAuthenticator>(sp => new SessionAuthenticator(
            sp.GetRequiredService<SessionLookupBatcher>(),
            sp.GetRequiredService<SessionCache>(),
            sp.GetRequiredService<SessionActivityQueue>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<SessionOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            previous is null ? null : CreateFallback(sp, previous),
            sp.GetService<SessionLookupMetrics>()));

        services.TryAddSingleton<ISessionIssuer, SessionIssuer>();
        services.TryAddSingleton<ISessionRevoker, SessionRevoker>();
        services.TryAddSingleton<ISignInCompleter, SignInCompleter>();

        services.AddSingleton<SessionEndPoller>();
        services.AddHostedServiceForRole<SessionEndPoller>(NodeRole.Api);

        // Readiness waits for the end poll's first success, on exactly the nodes the poll runs on (the api role, judged
        // when the health check service is built, after the node's roles are known). A container without a node (a
        // test of this module alone) has neither the poll nor the check.
        services.AddHealthChecks();
        services.AddOptions<HealthCheckServiceOptions>().Configure<IServiceProvider>(static (options, provider) =>
        {
            if (provider.GetService<INodeInfo>() is { } node && node.HasRole(NodeRole.Api))
            {
                options.Registrations.Add(new HealthCheckRegistration(
                    SessionEndPollHealthCheck.Name,
                    static sp => new SessionEndPollHealthCheck(sp.GetRequiredService<SessionCache>()),
                    HealthStatus.Unhealthy,
                    ["ready"]));
            }
        });

        services.AddSingleton<SessionActivityWriter>();
        services.AddHostedServiceForRole<SessionActivityWriter>(NodeRole.Api);
        services.AddSingleton<SessionSweeper>();
        services.AddHostedServiceForRole<SessionSweeper>(NodeRole.Worker);

        // With a single registered scheme ASP.NET Core would promote it to the default and run it on
        // every request (/ws, health probes, ping). There is never a default scheme here
        // (docs/identity.md); endpoints ask for a session with RequireSession().
        services.AddSingleton<IAuthenticationSchemeProvider, ExplicitDefaultSchemeProvider>();
        new AuthenticationBuilder(services)
            .AddScheme<AuthenticationSchemeOptions, SessionAuthenticationHandler>(IdentityAuthenticationSchemes.Session, displayName: null, configureOptions: null);
    }

    /// <summary>
    /// Maps sign-out and other session endpoints under <c>/api/v1/auth</c>.
    /// </summary>
    public static void MapEndpoints(RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);
        SessionEndpoints.Map(group);
    }

    private static ISessionAuthenticator CreateFallback(IServiceProvider services, ServiceDescriptor descriptor) =>
        (ISessionAuthenticator)(descriptor.ImplementationInstance
            ?? descriptor.ImplementationFactory?.Invoke(services)
            ?? ActivatorUtilities.CreateInstance(services, descriptor.ImplementationType!));
}
