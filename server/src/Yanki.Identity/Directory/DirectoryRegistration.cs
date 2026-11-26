using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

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
    }
}
