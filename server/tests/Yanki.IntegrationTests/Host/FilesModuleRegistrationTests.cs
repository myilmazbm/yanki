using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Yanki.Core.Diagnostics;
using Yanki.Core.Files;
using Yanki.Files;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// The real host composes the files module (Modules.cs, no test services): the blob store and the share status that
/// wave-1 endpoints take, the share's readiness entry (criterion 10) and the doctor check. Without
/// <c>AddYankiFiles</c> in <c>Modules.AddModules</c> they would exist only in tests.
/// </summary>
public sealed class FilesModuleRegistrationTests : IDisposable
{
    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "yanki-tests", "files-module-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => RoleHost.DeleteDataDirectory(_dataDirectory);

    [Fact]
    public async Task The_real_host_registers_the_files_module()
    {
        // Built the way serve builds a node (ValidateStartup, then ConfigureApplication); not started.
        await using var app = RoleHost.Build("api", _dataDirectory);

        Assert.IsType<ShareBlobStore>(app.Services.GetRequiredService<IBlobStore>());
        Assert.NotNull(app.Services.GetRequiredService<IFileShareStatus>());
        Assert.Contains(app.Services.GetServices<IDoctorCheck>(), static check => check is FileShareDoctorCheck);
        Assert.Contains(
            app.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations,
            static registration => registration.Name == FileShareHealthCheck.Name && registration.Tags.Contains("ready"));
    }
}
