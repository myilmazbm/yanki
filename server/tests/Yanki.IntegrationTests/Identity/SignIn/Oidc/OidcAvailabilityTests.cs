using System.Net;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Diagnostics;
using Yanki.Core.Identity;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.SignIn.Oidc;

/// <summary>
/// The OIDC sign-in runs only on a node that shares the cluster key ring: otherwise a sign-in started on
/// one node would fail silently on the next. Such a node refuses with 503 and says why.
/// </summary>
public sealed class OidcAvailabilityTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static CancellationToken Timeout => new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token;

    [RequiresSqlServerFact]
    public async Task Outside_development_without_a_protection_descriptor_the_sign_in_is_off_and_says_why()
    {
        CancellationToken ct = Timeout;
        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture, "Production", descriptor: null);
        await scenario.SeedAsync(ct, protectSecret: false);

        using HttpResponseMessage start = await scenario.StartAsync(scenario.Node, new TestCookies(), null, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, start.StatusCode);
        Assert.False(start.Headers.Contains("Set-Cookie"));
        Assert.Equal(0, scenario.Provider.MetadataRequests);

        using HttpClient client = scenario.Node.CreateBrowser();
        using HttpResponseMessage callback = await client.GetAsync(new Uri("/api/v1/auth/oidc/callback?code=x&state=y", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, callback.StatusCode);

        DoctorResult doctor = await Doctor(scenario.Node).RunAsync(ct);
        Assert.Equal(DoctorSeverity.Error, doctor.Severity);
        Assert.Contains("ProtectionDescriptor", doctor.Message, StringComparison.Ordinal);
        Assert.Contains(scenario.Node.Logs.Lines, static line => line.Contains("OIDC sign-in is disabled on this node", StringComparison.Ordinal));
    }

    [RequiresSqlServerFact]
    public async Task A_protected_ring_that_still_holds_an_unencrypted_key_turns_the_sign_in_off()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // DPAPI-NG is Windows only, like production.
        }

        CancellationToken ct = Timeout;

        // A development node wrote an unencrypted key (and seeded the source with it); the same
        // database then runs protected.
        await using (OidcScenario development = await OidcScenario.CreateAsync(fixture))
        {
            await development.Node.Services.GetRequiredService<ISecretProtector>().ProtectAsync("probe", ct);
        }

        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture, "Production", descriptor: "LOCAL=user");
        using HttpResponseMessage start = await scenario.StartAsync(scenario.Node, new TestCookies(), null, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, start.StatusCode);

        DoctorResult doctor = await Doctor(scenario.Node).RunAsync(ct);
        Assert.NotEqual(DoctorSeverity.Ok, doctor.Severity);
        Assert.Contains("WITHOUT encryption", doctor.Message, StringComparison.Ordinal);

        // The operator's remedy; a fresh node (the check is cached per node) can run the sign-in.
        await using (SqlConnection connection = await fixture.OpenAsync(ct))
        await using (var command = new SqlCommand("DELETE FROM data_protection_keys WHERE xml NOT LIKE '%encryptedSecret%';", connection))
        {
            await command.ExecuteNonQueryAsync(ct);
        }

        OidcTestHost fresh = await scenario.AddNodeAsync("Production", "LOCAL=user");
        await scenario.SeedAsync(ct, via: fresh);
        using HttpResponseMessage restarted = await scenario.StartAsync(fresh, new TestCookies(), null, ct);
        Assert.Equal(HttpStatusCode.Redirect, restarted.StatusCode);
    }

    private static IDoctorCheck Doctor(OidcTestHost node) =>
        node.Services.GetServices<IDoctorCheck>().Single(static check => check.Name == "oidc");
}
