using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Data;
using Yanki.Server.Hosting;

namespace Yanki.Server.Diagnostics;

/// <summary>
/// <c>clock</c>: the offset of this machine's clock from the SQL Server clock, the one clock every node
/// shares (node liveness in <c>cluster_nodes</c> is judged by it). On a node in the broadcast mesh (an api node;
/// <see cref="HostingPlan.JoinsBroadcast"/>) two nodes that are each
/// within half of <c>Yanki:Cluster:MaxClockSkewMs</c> of SQL are within the whole of it of each other, so
/// more than half is a warning and more than the whole an error; the mesh then widens its catch-up margin
/// and logs an error (docs/protocol.md "Mesh (M2)"). Elsewhere only Kerberos' 5 minutes matter.
/// </summary>
internal sealed class ClockDoctorCheck(
    HostingPlan plan,
    IOptions<ClusterOptions> cluster,
    SqlConnectionSource connections,
    TimeProvider timeProvider) : IDoctorCheck
{
    /// <summary>Kerberos' default tolerance.</summary>
    private static readonly TimeSpan KerberosSkew = TimeSpan.FromMinutes(5);

    /// <inheritdoc />
    public string Name => "clock";

    /// <inheritdoc />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A doctor check reports every failure as a row and never throws.")]
    public async Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        TimeSpan offset;
        TimeSpan roundTrip;
        try
        {
            await using var connection = await connections.OpenProbeAsync(cancellationToken);
            await using var command = new SqlCommand("SELECT SYSUTCDATETIME();", connection)
            {
                CommandTimeout = connections.CommandTimeoutSeconds,
            };

            // Warm up once so the measured round trip is the query, not the first-call overhead.
            _ = await command.ExecuteScalarAsync(cancellationToken);

            var before = timeProvider.GetUtcNow();
            var sqlNow = (DateTime)(await command.ExecuteScalarAsync(cancellationToken))!;
            var after = timeProvider.GetUtcNow();

            roundTrip = after - before;
            var localMidpoint = before + (roundTrip / 2);
            offset = new DateTimeOffset(DateTime.SpecifyKind(sqlNow, DateTimeKind.Utc)) - localMidpoint;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return DoctorResult.Warning($"Cannot read the SQL Server clock ({ex.GetType().Name}); see the 'sql' row.");
        }

        var magnitude = offset.Duration();
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["offsetMs"] = offset.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture),
            ["roundTripMs"] = roundTrip.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture),
        };

        // The estimate is off by at most half the round trip.
        var uncertainty = roundTrip / 2;
        var text = string.Create(
            CultureInfo.InvariantCulture,
            $"This clock is {offset.TotalMilliseconds:+0;-0;0} ms from the SQL Server clock (+/- {uncertainty.TotalMilliseconds:0} ms).");

        if (magnitude - uncertainty > KerberosSkew)
        {
            return DoctorResult.Error(text + " Kerberos refuses more than 5 minutes; fix the time service.", details);
        }

        if (!plan.JoinsBroadcast)
        {
            return magnitude - uncertainty > TimeSpan.FromSeconds(60)
                ? DoctorResult.Warning(text + " Check the time service.", details)
                : DoctorResult.Ok(text, details);
        }

        var allowed = TimeSpan.FromMilliseconds(cluster.Value.MaxClockSkewMs);
        details["maxClockSkewMs"] = cluster.Value.MaxClockSkewMs.ToString(CultureInfo.InvariantCulture);
        if (magnitude - uncertainty > allowed)
        {
            return DoctorResult.Error(text + " More than Yanki:Cluster:MaxClockSkewMs; fix the time service before this node joins the mesh.", details);
        }

        return magnitude > allowed / 2
            ? DoctorResult.Warning(text + " More than half of Yanki:Cluster:MaxClockSkewMs; two such nodes may exceed it.", details)
            : DoctorResult.Ok(text, details);
    }
}
