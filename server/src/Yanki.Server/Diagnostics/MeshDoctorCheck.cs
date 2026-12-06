using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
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

        // The address the listener binds, read and refused exactly as the start reads and refuses it.
        IPAddress? listenAddress;
        try
        {
            listenAddress = MeshListener.MeshAddress(cluster.Value);
            details["meshListenAddress"] = listenAddress?.ToString() ?? "every address";
            if (listenAddress is not null)
            {
                MeshListener.RequireOnThisMachine(listenAddress, MeshListener.MachineAddresses());
            }
        }
        catch (YankiStartupException ex)
        {
            return Task.FromResult(DoctorResult.Error(ex.Message, details));
        }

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

        if (IsPortTaken(listenAddress, plan.MeshPort, IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()))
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

    /// <summary>
    /// Whether a listener already holds the port where the mesh listener would bind it: with no listen address
    /// (every address, IPv4 and IPv6) any listener on the port; with one address, a listener on that address or on
    /// its family's wildcard (<c>0.0.0.0</c> for IPv4, <c>[::]</c> for IPv6; a dual-mode socket appears as both).
    /// Reads the system's listener table only: nothing is bound, so the check leaves no listener behind.
    /// </summary>
    /// <param name="listenAddress">What <see cref="MeshListener.MeshAddress"/> returns.</param>
    /// <param name="port">The mesh port.</param>
    /// <param name="listeners">The machine's active TCP listeners.</param>
    internal static bool IsPortTaken(IPAddress? listenAddress, int port, IEnumerable<IPEndPoint> listeners) =>
        listeners.Any(held => held.Port == port && (listenAddress is null || Overlaps(listenAddress, held.Address)));

    private static bool Overlaps(IPAddress listenAddress, IPAddress held) =>
        held.AddressFamily == listenAddress.AddressFamily &&
        (held.Equals(listenAddress) ||
            held.Equals(listenAddress.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any));
}
