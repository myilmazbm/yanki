using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;

namespace Yanki.Files.Scanning;

/// <summary>Registration of the file check job and the antimalware scanner (m4-files-scan).</summary>
public static class FileScanningRegistration
{
    /// <summary>
    /// Registers the scanner (AMSI), Defender's status reader (WMI, read-only), the standard test sample, the proof store and action, the worker's
    /// automatic proof (<see cref="ScannerProofRenewal"/>), the one path for content the file system took (<see cref="FileContentLoss"/>), the check job's processor and
    /// its worker (started on <c>worker</c> nodes only), the watch of provider calls with its readiness entry
    /// (<c>files-scanner</c>, tag <c>ready</c>, degraded at worst), and the <c>files-scanner</c> doctor check. Idempotent; expects
    /// <c>AddYankiFiles</c> (options, blob store, policy reader), <c>AddYankiData</c> and the host's <c>IMeterFactory</c>. A test registers its own
    /// <see cref="IMalwareScanner"/>, <see cref="IDefenderStatusReader"/>, <see cref="IScannerTestSample"/>, <see cref="FileCheckTimings"/> or <see cref="ContentProbePause"/> first. The verdict
    /// writer and publisher are m4-files-message's; without a writer the worker logs an error and does not run.
    /// </summary>
    public static IServiceCollection AddYankiFileScanning(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (!services.Any(static d => d.ServiceType == typeof(ScanCallWatch)))
        {
            services.AddSingleton<ScanCallWatch>();
            services.AddHealthChecks().AddCheck<FileScannerHealthCheck>(FileScannerHealthCheck.Name, HealthStatus.Degraded, ["ready"]);
        }

        services.TryAddSingleton<AmsiScanner>();
        services.TryAddSingleton<IMalwareScanner>(static sp => sp.GetRequiredService<AmsiScanner>());
        services.TryAddSingleton<IScannerTestSample, StandardScannerTestSample>();
        services.TryAddSingleton<IDefenderStatusReader, WmiDefenderStatusReader>();
        services.TryAddSingleton<DefenderStatusMonitor>();
        services.TryAddSingleton(FileCheckTimings.Default);
        services.TryAddSingleton(static sp => new ContentProbePause(sp.GetService<TimeProvider>() ?? TimeProvider.System, ContentProbePause.DefaultLength));
        services.TryAddSingleton<ScannerProofStore>();
        services.TryAddSingleton<FileCheckStore>();
        services.TryAddSingleton<FileCheckProcessor>();
        services.TryAddSingleton<ScannerProofAction>();
        services.TryAddSingleton<ScannerProofRenewal>();
        services.TryAddSingleton<FileContentLoss>();
        services.AddHostedServiceForRole<FileCheckWorker>(NodeRole.Worker);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDoctorCheck, FileScannerDoctorCheck>());
        return services;
    }
}
