using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Files;

namespace Yanki.Files;

/// <summary>Registration of the files module's ground (m4-files-store); wave-1 packages add their services next to it.</summary>
public static class FilesRegistration
{
    /// <summary>
    /// Registers <c>Yanki:Files</c>, the blob store, the share status and its monitor, the readiness check (tag
    /// <c>ready</c>, degraded at worst), the doctor check and the policy reader. Idempotent. Every node registers it; the
    /// monitor works on <c>api</c> and <c>worker</c> nodes only. Expects <c>AddYankiData</c> (SQL) and the host's
    /// <see cref="TimeProvider"/> and <c>INodeInfo</c>.
    /// </summary>
    public static IServiceCollection AddYankiFiles(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (services.Any(static d => d.ServiceType == typeof(FilesMarker)))
        {
            return services;
        }

        services.AddSingleton<FilesMarker>();
        services.AddYankiFilesOptions(configuration);
        services.TryAddSingleton(TimeProvider.System);

        services.TryAddSingleton<FileShareStatus>();
        services.TryAddSingleton<IFileShareStatus>(static sp => sp.GetRequiredService<FileShareStatus>());
        services.TryAddSingleton<IBlobStore, ShareBlobStore>();
        services.TryAddSingleton<FileShareCheckStore>();
        services.TryAddSingleton<FilePolicyReader>();

        // Started on every node; it returns at once on a node without the api or worker role (two roles, one service:
        // AddHostedServiceForRole gates on one role set).
        services.AddSingleton<FileShareMonitor>();
        services.AddSingleton<IHostedService>(static sp => sp.GetRequiredService<FileShareMonitor>());

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDoctorCheck, FileShareDoctorCheck>());
        services.AddHealthChecks().AddCheck<FileShareHealthCheck>(FileShareHealthCheck.Name, HealthStatus.Degraded, ["ready"]);
        return services;
    }

    private sealed class FilesMarker;
}
