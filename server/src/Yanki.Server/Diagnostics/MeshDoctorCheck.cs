using System.Globalization;
using System.Net.NetworkInformation;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Data;
using Yanki.Realtime.Cluster;
using Yanki.Server.Hosting;

namespace Yanki.Server.Diagnostics;

/// <summary>
/// <c>mesh</c>: whether this node runs the mesh listener, and if so whether its certificate can serve both
/// sides of a link (K4), whether the port is free and, on a node in the broadcast mesh, how the SQL pool is sized
/// (the catch-up margin rests on it). The options themselves are checked by <c>config</c>.
/// </summary>
internal sealed class MeshDoctorCheck(
    HostingPlan plan,
    IOptions<ClusterOptions> cluster,
    IOptions<DatabaseOptions> database,
    TimeProvider timeProvider) : IDoctorCheck
{
    /// <inheritdoc />
    public string Name => "mesh";

    /// <inheritdoc />
    public Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["roles"] = NodeRoles.Format(plan.Roles),
            ["enabled"] = cluster.Value.Enabled ? "true" : "false",
        };

        if (!plan.MeshListener)
        {
            var reason = cluster.Value.Enabled
                ? "Yanki:Cluster:Enabled is true, but only api and search nodes open the mesh port; this node opens none."
                : "The mesh is off (Yanki:Cluster:Enabled is false): a single node, events reach local connections only.";
            return Task.FromResult(DoctorResult.Ok(reason, details));
        }

        details["meshPort"] = plan.MeshPort.ToString(CultureInfo.InvariantCulture);
        if (plan.JoinsBroadcast)
        {
            // The catch-up margin and the pool it rests on are the broadcast mesh's; a search-only node has neither.
            details["pool"] = SqlConnectionPoolDefaults.Describe(database.Value.ConnectionString);
            details["catchUpMarginMs"] = cluster.Value.CatchUpMarginMs.ToString(CultureInfo.InvariantCulture);
        }

        details["allowedPeers"] = string.Create(
            CultureInfo.InvariantCulture,
            $"{cluster.Value.AllowedPeerThumbprints.Length} thumbprint(s), {cluster.Value.AllowedPeerSubjects.Length} subject(s)");

        // Constructed here, not injected: a broken certificate must be a row, not a failed doctor run.
        using var mesh = new MeshCertificate(cluster);
        try
        {
            var certificate = mesh.Certificate;
            details["certificate"] = mesh.Description;

            var now = timeProvider.GetUtcNow().UtcDateTime;
            if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
            {
                return Task.FromResult(DoctorResult.Error("The mesh certificate is outside its validity period.", details));
            }

            if (!certificate.HasPrivateKey)
            {
                return Task.FromResult(DoctorResult.Error("The mesh certificate has no private key available to this account.", details));
            }

            if (!MeshPeerCertificatePolicy.HasUsage(certificate, MeshCertificatePurpose.Client) ||
                !MeshPeerCertificatePolicy.HasUsage(certificate, MeshCertificatePurpose.Server))
            {
                return Task.FromResult(DoctorResult.Error(
                    "The mesh certificate must allow both TLS client and server authentication (K4).",
                    details));
            }

            var remaining = certificate.NotAfter.ToUniversalTime() - now;
            if (remaining <= CertificateDoctorCheck.ExpiryWarningWindow)
            {
                return Task.FromResult(DoctorResult.Warning(
                    string.Create(CultureInfo.InvariantCulture, $"The mesh certificate expires in {remaining.Days} day(s)."),
                    details));
            }
        }
        catch (YankiStartupException ex)
        {
            return Task.FromResult(DoctorResult.Error(ex.Message, details));
        }

        if (IsListening(plan.MeshPort))
        {
            details["portInUse"] = "true";
            return Task.FromResult(DoctorResult.Warning(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"TCP {plan.MeshPort} is in use: expected while the Yanki service runs on this machine, otherwise another program holds the mesh port."),
                details));
        }

        return Task.FromResult(DoctorResult.Ok("The mesh certificate can serve both sides of a link and the mesh port is free.", details));
    }

    private static bool IsListening(int port) =>
        IPGlobalProperties.GetIPGlobalProperties()
            .GetActiveTcpListeners()
            .Any(endpoint => endpoint.Port == port);
}
