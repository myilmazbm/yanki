using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Yanki.Core.Diagnostics;
using Yanki.Core.Identity;
using Yanki.Data;
using Yanki.Identity.Secrets;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.Foundation;

/// <summary>
/// The cluster key ring in SQL and the secret protector on it (decision K6). Each container built here
/// stands for one node; two containers on the same database are two nodes.
/// </summary>
public sealed class KeyRingTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    [RequiresSqlServerFact]
    public async Task Development_without_a_descriptor_shares_an_unprotected_key_ring_between_nodes()
    {
        await ClearKeyRingAsync();
        await using ServiceProvider nodeA = BuildNode(Environments.Development, descriptor: null);
        await using ServiceProvider nodeB = BuildNode(Environments.Development, descriptor: null);

        string blob = await nodeA.GetRequiredService<ISecretProtector>().ProtectAsync("bind-password", CancellationToken.None);

        Assert.StartsWith("dp1:", blob, StringComparison.Ordinal);
        Assert.DoesNotContain("bind-password", blob, StringComparison.Ordinal);
        Assert.Equal("bind-password", await nodeB.GetRequiredService<ISecretProtector>().UnprotectAsync(blob, CancellationToken.None));
        Assert.True(await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM data_protection_keys;", CancellationToken.None) >= 1);

        DoctorResult doctor = await KeyRingCheck(nodeA).RunAsync(CancellationToken.None);
        Assert.Equal(DoctorSeverity.Warning, doctor.Severity);
    }

    [RequiresSqlServerFact]
    public async Task A_descriptor_encrypts_the_key_ring_at_rest()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // DPAPI-NG is Windows only, like production.
        }

        // LOCAL=user needs no domain; production uses SID=<group>, which the lab verifies.
        await ClearKeyRingAsync();
        await using ServiceProvider node = BuildNode(Environments.Production, descriptor: "LOCAL=user");

        DoctorResult doctor = await KeyRingCheck(node).RunAsync(CancellationToken.None);

        Assert.Equal(DoctorSeverity.Ok, doctor.Severity);
        string? xml = await fixture.ScalarAsync<string>("SELECT TOP (1) xml FROM data_protection_keys;", CancellationToken.None);
        Assert.Contains("encryptedSecret", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("<masterKey", xml, StringComparison.Ordinal);
    }

    [RequiresSqlServerFact]
    public async Task A_protected_node_refuses_a_ring_that_still_holds_an_unencrypted_key()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // DPAPI-NG is Windows only, like production.
        }

        // Development wrote an unencrypted key; the same database now runs with a descriptor.
        await ClearKeyRingAsync();
        await using (ServiceProvider development = BuildNode(Environments.Development, descriptor: null))
        {
            await development.GetRequiredService<ISecretProtector>().ProtectAsync("dev-secret", CancellationToken.None);
        }

        await using (ServiceProvider node = BuildNode(Environments.Production, descriptor: "LOCAL=user"))
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await node.GetRequiredService<ISecretProtector>().ProtectAsync("bind-password", CancellationToken.None));
            Assert.Contains("WITHOUT encryption", error.Message, StringComparison.Ordinal);

            DoctorResult doctor = await KeyRingCheck(node).RunAsync(CancellationToken.None);
            Assert.Equal(DoctorSeverity.Error, doctor.Severity);
            Assert.Contains("DELETE FROM data_protection_keys", doctor.Message, StringComparison.Ordinal);
        }

        // The remedy the message gives, then a restarted node: a protected key is created and used.
        await ExecuteAsync("DELETE FROM data_protection_keys WHERE xml NOT LIKE '%encryptedSecret%';");
        await using ServiceProvider restarted = BuildNode(Environments.Production, descriptor: "LOCAL=user");
        DoctorResult healthy = await KeyRingCheck(restarted).RunAsync(CancellationToken.None);
        Assert.Equal(DoctorSeverity.Ok, healthy.Severity);
    }

    [RequiresSqlServerFact]
    public async Task Outside_development_without_a_descriptor_secrets_fail_with_a_configuration_error()
    {
        await using ServiceProvider node = BuildNode(Environments.Production, descriptor: null);
        ISecretProtector protector = node.GetRequiredService<ISecretProtector>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await protector.ProtectAsync("bind-password", CancellationToken.None));
        Assert.Contains("ProtectionDescriptor", error.Message, StringComparison.Ordinal);

        DoctorResult doctor = await KeyRingCheck(node).RunAsync(CancellationToken.None);
        Assert.Equal(DoctorSeverity.Error, doctor.Severity);
    }

    private static IDoctorCheck KeyRingCheck(IServiceProvider node) =>
        node.GetServices<IDoctorCheck>().Single(check => check.Name == "keyring");

    private ServiceProvider BuildNode(string environment, string? descriptor)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Yanki:Database:ConnectionString"] = fixture.ConnectionString,
                [$"{KeyRingOptions.SectionName}:ProtectionDescriptor"] = descriptor,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton<IHostEnvironment>(new HostingEnvironment { EnvironmentName = environment, ApplicationName = "Yanki" });
        services.AddYankiData(configuration);
        SecretsRegistration.AddServices(services, configuration);
        return services.BuildServiceProvider();
    }

    // Product code never deletes keys; tests start from an empty ring so each mode creates its own.
    private Task ClearKeyRingAsync() => ExecuteAsync("DELETE FROM data_protection_keys;");

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = await fixture.OpenAsync(CancellationToken.None);
        await using var command = new Microsoft.Data.SqlClient.SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
