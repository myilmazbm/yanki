using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Yanki.Core.Diagnostics;
using Yanki.Core.Identity;

namespace Yanki.Identity.Secrets;

/// <summary>
/// The cluster key ring and <see cref="ISecretProtector"/> (decision K6). Owned by m1-foundation;
/// m1-oidc and the cookie code use the same key ring through <see cref="IDataProtectionProvider"/>
/// with their own purposes and own nothing here.
/// </summary>
internal static class SecretsRegistration
{
    /// <summary>Application discriminator shared by every node, so all of them read one key ring.</summary>
    internal const string ApplicationName = "Yanki";

    public static void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<KeyRingOptions>().Bind(configuration.GetSection(KeyRingOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<KeyRingState>();

        services.AddDataProtection().SetApplicationName(ApplicationName);

        // Decided when the key manager is first built, from the resolved state. NotConfigured leaves
        // the framework default (a node-local key ring), which is exactly what a node had before.
        services.AddOptions<KeyManagementOptions>()
            .Configure<KeyRingState, IServiceScopeFactory, TimeProvider, ILoggerFactory>(
                static (options, state, scopes, time, loggers) =>
                {
                    if (!state.UsesClusterKeyRing)
                    {
                        return;
                    }

                    options.XmlRepository = new SqlXmlRepository(scopes, time);
                    options.XmlEncryptor = null;
                    if (state.Mode == KeyRingMode.Protected && OperatingSystem.IsWindows())
                    {
                        options.XmlEncryptor = new DpapiNGXmlEncryptor(
                            state.Descriptor!, DpapiNGProtectionDescriptorFlags.None, loggers);
                    }
                });

        services.TryAddSingleton<KeyRingInspector>();
        services.TryAddSingleton<ISecretProtector, DataProtectionSecretProtector>();
        services.AddSingleton<IDoctorCheck, KeyRingDoctorCheck>();
        services.AddHostedService<KeyRingStartupLog>();
    }
}
