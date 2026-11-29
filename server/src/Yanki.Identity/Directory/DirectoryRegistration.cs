using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Core.Identity;
using Yanki.Identity.Directory.Ldap;

namespace Yanki.Identity.Directory;

/// <summary>
/// Registration point of the directory area. Owned by work package <c>m1-directory</c>
/// (<c>docs/m1-plan.md</c> section 3): only that package edits this file and the folder it is in.
/// </summary>
internal static class DirectoryRegistration
{
    /// <summary>
    /// Registers <c>IDirectoryUserResolver</c>, <c>IDirectoryCredentialVerifier</c>, <c>IDirectorySyncTrigger</c>,
    /// the Active Directory <c>IIdentitySourceConfigHandler</c>, the sync job and scheduler and the <c>ad</c>
    /// doctor check. Binds <see cref="IdentityConfigurationSections.Directory"/>.
    /// </summary>
    public static void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<DirectoryOptions>()
            .Bind(configuration.GetSection(IdentityConfigurationSections.Directory))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);

        // The LDAP wire: the one seam tests replace.
        services.TryAddSingleton<ILdapConnector, ProtocolsLdapConnector>();

        services.TryAddSingleton<DirectoryStore>();
        services.TryAddSingleton<DirectoryConnections>();
        services.TryAddSingleton<DirectorySessionRevocation>();
        services.TryAddSingleton<DirectoryRefresher>();
        services.TryAddSingleton<DirectorySyncer>();

        services.TryAddSingleton<IDirectoryUserResolver, DirectoryUserResolver>();
        services.TryAddSingleton<IDirectoryCredentialVerifier, DirectoryCredentialVerifier>();
        services.TryAddSingleton<IDirectorySyncTrigger, DirectorySyncTrigger>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIdentitySourceConfigHandler, ActiveDirectoryConfigHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDoctorCheck, ActiveDirectoryDoctorCheck>());

        services.AddHostedServiceForRole<DirectorySyncWorker>(NodeRole.Worker);
    }
}
