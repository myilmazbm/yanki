using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Core.Identity;

namespace Yanki.Identity.SignIn.Oidc;

/// <summary>
/// Registration point of the OIDC sign-in area. Owned by work package <c>m1-oidc</c>
/// (<c>docs/m1-plan.md</c> section 3): only that package edits this file and the folder it is in.
/// </summary>
internal static class OidcSignInRegistration
{
    /// <summary>Rate limit policy of every OIDC endpoint: a fixed window per client address.</summary>
    internal const string RateLimitPolicy = "yanki.oidc";

    /// <summary>
    /// Adds the OIDC relying party (decision K3), the OIDC <c>IIdentitySourceConfigHandler</c> and the
    /// native-client handoff. Binds <see cref="IdentityConfigurationSections.Oidc"/>.
    /// </summary>
    public static void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<OidcOptions>()
            .Bind(configuration.GetSection(OidcOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OidcOptions>, OidcOptionsValidation>());
        services.TryAddSingleton(TimeProvider.System);

        services.AddHttpClient(OidcMetadataCache.HttpClientName, static (provider, client) =>
            {
                client.Timeout = provider.GetRequiredService<IOptions<OidcOptions>>().Value.BackchannelTimeout;
                client.MaxResponseContentBufferSize = 1024 * 1024;
            })
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
            });

        // The endpoints are anonymous and a callback costs a provider round trip and an audit row: one
        // client address gets OidcOptions.RateLimitPermits requests per window (429 beyond, the status
        // the foundation's AddRateLimiter sets).
        services.Configure<RateLimiterOptions>(static options => options.AddPolicy(RateLimitPolicy, static context =>
        {
            OidcOptions settings = context.RequestServices.GetRequiredService<IOptions<OidcOptions>>().Value;
            return RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? string.Empty,
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = settings.RateLimitPermits,
                    Window = settings.RateLimitWindow,
                    QueueLimit = 0,
                    AutoReplenishment = true,
                });
        }));

        services.TryAddSingleton<OidcAvailability>();
        services.TryAddSingleton<OidcStateProtector>();
        services.TryAddSingleton<OidcStateReplayGuard>();
        services.TryAddSingleton<OidcMetadataCache>();
        services.TryAddSingleton<OidcTokenService>();
        services.TryAddSingleton<OidcSourceStore>();
        services.TryAddSingleton<OidcWebSignInPage>();

        services.AddSingleton<IIdentitySourceConfigHandler, OidcSourceConfigHandler>();
        services.AddSingleton<IDoctorCheck, OidcDoctorCheck>();
        services.AddHostedService<OidcStartupLog>();
        services.AddHostedServiceForRole<OidcHandoffPurgeService>(NodeRole.Worker);
    }

    /// <summary>
    /// Maps the OIDC start, callback and handoff endpoints under <c>/api/v1/auth</c>.
    /// </summary>
    public static void MapEndpoints(RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);
        OidcEndpoints.Map(group).RequireRateLimiting(RateLimitPolicy);
    }
}
