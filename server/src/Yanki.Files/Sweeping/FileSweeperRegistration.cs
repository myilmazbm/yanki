using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Hosting;

namespace Yanki.Files.Sweeping;

/// <summary>Registration of the file sweeper (m4-files-sweeper).</summary>
public static class FileSweeperRegistration
{
    /// <summary>
    /// Registers the file sweeper: its SQL store and the hosted service, started on <c>worker</c> nodes only. Adds the
    /// files module first (<see cref="FilesRegistration.AddYankiFiles"/>, idempotent). Expects <c>AddYankiData</c>.
    /// </summary>
    public static IServiceCollection AddYankiFileSweeper(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddYankiFiles(configuration);
        services.TryAddSingleton<FileSweepStore>();
        services.AddHostedServiceForRole<FileSweeper>(NodeRole.Worker);
        return services;
    }
}
