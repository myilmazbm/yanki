using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Data;
using Yanki.Files;
using Yanki.Files.Scanning;

namespace Yanki.UnitTests.Files.Scanning;

/// <summary>
/// <c>AddYankiFileScanning</c> composes over the files module and the data layer (what the lead's one line in
/// <c>Modules.AddModules</c> will rely on): the product scanner and sample, the job, the worker gated to the worker role,
/// the proof action and the doctor check. Nothing is started and the sample is never made.
/// </summary>
public sealed class FileScanningRegistrationTests
{
    [Fact]
    public void The_scanning_module_composes_with_the_product_scanner_and_sample()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Yanki:Database:ConnectionString"] = "Server=(localdb)\\none;Database=yanki_unit;Integrated Security=true",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMetrics(); // the host's, as every composition root has it (the stuck-call gauge's meter)
        services.AddSingleton(configuration);
        services.AddSingleton<INodeInfo>(NodeInfo.Create(new NodeOptions { Id = "unit", Roles = "worker" }, TimeProvider.System));
        services.AddYankiData(configuration);
        services.AddYankiFiles(configuration);
        services.AddYankiFileScanning();
        services.AddYankiFileScanning(); // idempotent

        using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        Assert.IsType<AmsiScanner>(provider.GetRequiredService<IMalwareScanner>());
        Assert.IsType<StandardScannerTestSample>(provider.GetRequiredService<IScannerTestSample>());
        Assert.NotNull(provider.GetRequiredService<FileCheckProcessor>());
        Assert.NotNull(provider.GetRequiredService<ScannerProofAction>());
        Assert.Single(provider.GetServices<IDoctorCheck>(), static c => c is FileScannerDoctorCheck);
        Assert.Single(provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations, static r => r.Name == FileScannerHealthCheck.Name && r.Tags.Contains("ready"));
        Assert.Single(
            provider.GetServices<IHostedService>(),
            static s => s is RoleGatedHostedService<FileCheckWorker> { Role: NodeRole.Worker });
    }
}
