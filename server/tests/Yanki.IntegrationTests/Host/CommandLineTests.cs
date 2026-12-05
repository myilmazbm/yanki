using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Yanki.Server.Cli;
using Yanki.Realtime.Cluster;
using Yanki.Server.Hosting;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// Covers the parts of the command line that the Windows service, the deployment scripts and the
/// ASP.NET Core test host depend on. These run the real entry point, so every case must terminate.
/// </summary>
public sealed class CommandLineTests
{
    static CommandLineTests() => YankiTestEnvironment.Ensure();

    [Fact]
    public void Host_settings_are_extracted_from_the_raw_command_line()
    {
        string[] args =
        [
            "serve",
            "--ENVIRONMENT=Development",
            "--role", "api",
            "--contentRoot", @"C:\yanki",
            "--applicationName=yanki",
            "--set", "Yanki:Server:DrainSeconds=60",
        ];

        Assert.Equal(
            ["--ENVIRONMENT=Development", "--contentRoot", @"C:\yanki", "--applicationName=yanki"],
            HostStartupArguments.ExtractHostSettings(args));
    }

    [Fact]
    public void Yanki_options_are_not_mistaken_for_host_settings()
    {
        Assert.Empty(HostStartupArguments.ExtractHostSettings(["doctor", "--role", "api,worker", "--urls", "https://+:8443"]));
    }

    [Fact]
    public void Content_root_from_the_command_line_is_detected()
    {
        var withRoot = HostStartupArguments.Empty with
        {
            HostSettings = HostStartupArguments.ExtractHostSettings(["--contentRoot=C:\\yanki"]),
        };
        Assert.True(withRoot.HasContentRoot);
        Assert.False(HostStartupArguments.Empty.HasContentRoot);
    }

    [Fact]
    public async Task Version_command_succeeds()
    {
        Assert.Equal(ExitCode.Success, await YankiCommandLine.RunAsync(["version"], CancellationToken.None));
    }

    [Fact]
    public async Task Mistyped_command_fails_without_starting_a_host()
    {
        Assert.Equal(ExitCode.Failure, await YankiCommandLine.RunAsync(["doctorr"], CancellationToken.None));
    }

    [Fact]
    public async Task Unknown_option_fails_without_starting_a_host()
    {
        Assert.Equal(ExitCode.Failure, await YankiCommandLine.RunAsync(["version", "--nope"], CancellationToken.None));
    }

    [Fact]
    public async Task Invalid_role_is_reported_as_a_configuration_error()
    {
        Assert.Equal(
            ExitCode.InvalidConfiguration,
            await YankiCommandLine.RunAsync(["config", "validate", "--role", "bogus"], CancellationToken.None));
    }

    [Fact]
    public async Task Invalid_module_options_are_reported_by_config_validate()
    {
        Assert.Equal(
            ExitCode.InvalidConfiguration,
            await YankiCommandLine.RunAsync(
                ["config", "validate", "--set", "Yanki:Database:ConnectionString="],
                CancellationToken.None));
    }

    [Fact]
    public async Task A_value_the_binder_cannot_convert_is_a_configuration_error_not_a_crash()
    {
        Assert.Equal(
            ExitCode.InvalidConfiguration,
            await YankiCommandLine.RunAsync(
                ["config", "validate", "--set", "Yanki:Operations:LossAuditEnabled=yes"],
                CancellationToken.None));
    }

    [Fact]
    public async Task Malformed_connection_string_is_reported_by_doctor_as_a_configuration_error()
    {
        Assert.Equal(
            ExitCode.InvalidConfiguration,
            await YankiCommandLine.RunAsync(
                ["doctor", "--set", "Yanki:Database:ConnectionString=Databse=x"],
                CancellationToken.None));
    }

    [Fact]
    public async Task Missing_config_file_is_reported_as_a_configuration_error()
    {
        Assert.Equal(
            ExitCode.InvalidConfiguration,
            await YankiCommandLine.RunAsync(["doctor", "--config", "no-such-file.json"], CancellationToken.None));
    }

    [Fact]
    public async Task Migrate_applies_the_schema_to_the_configured_database()
    {
        // Yanki.Data is wired into Modules.cs; the test environment points the host at a LocalDB
        // database, so `yanki migrate` must create/upgrade it and exit 0 (idempotent on re-run).
        Assert.Equal(
            ExitCode.Success,
            await YankiCommandLine.RunAsync(["migrate"], CancellationToken.None));
        Assert.Equal(
            ExitCode.Success,
            await YankiCommandLine.RunAsync(["migrate"], CancellationToken.None));
    }

    [Fact]
    public async Task Config_validate_accepts_the_shipped_defaults()
    {
        // All defaults except the url (plain http, so allowed explicitly): the default https url on DevCert is valid
        // only on an account with a usable development certificate (HostCompositionTests pins that refusal), which a
        // test must not depend on.
        Assert.Equal(
            ExitCode.Success,
            await YankiCommandLine.RunAsync(
                ["config", "validate", "--urls", "http://127.0.0.1:0", "--set", "Yanki:Server:AllowInsecureHttp=true"],
                CancellationToken.None));
    }

    [Fact]
    public async Task Config_validate_rejects_a_mesh_certificate_without_client_authentication()
    {
        // The same mesh certificate check serve runs (ValidateMesh): a server-only certificate cannot
        // dial a peer, so config validate must not call it valid. The client url is http, so the exit code is the
        // mesh certificate's alone, whatever development certificate the machine has.
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=node1.corp.example", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid(MeshPeerCertificatePolicy.ServerAuthenticationOid)], critical: false));
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(7));

        var directory = Path.Combine(Path.GetTempPath(), "yanki-tests", "validate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var passwordVariable = "YANKI_TEST_MESH_PFX_" + Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        var pfx = Path.Combine(directory, "mesh.pfx");
        await File.WriteAllBytesAsync(pfx, certificate.Export(X509ContentType.Pfx, password));
        Environment.SetEnvironmentVariable(passwordVariable, password);
        try
        {
            Assert.Equal(
                ExitCode.InvalidConfiguration,
                await YankiCommandLine.RunAsync(
                    [
                        "config", "validate", "--role", "api",
                        "--urls", "http://127.0.0.1:0",
                        "--set", "Yanki:Server:AllowInsecureHttp=true",
                        "--set", "Yanki:Cluster:Enabled=true",
                        "--set", $"Yanki:Cluster:MeshPort={RoleHost.FreePort().ToString(CultureInfo.InvariantCulture)}",
                        "--set", "Yanki:Cluster:Certificate:Source=Pfx",
                        "--set", $"Yanki:Cluster:Certificate:PfxPath={pfx}",
                        "--set", $"Yanki:Cluster:Certificate:PfxPasswordEnvVar={passwordVariable}",
                        "--set", $"Yanki:Cluster:AllowedPeerThumbprints:0={new string('A', 40)}",
                    ],
                    CancellationToken.None));
        }
        finally
        {
            Environment.SetEnvironmentVariable(passwordVariable, null);
            Directory.Delete(directory, recursive: true);
        }
    }
}
