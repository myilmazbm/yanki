using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Data;

namespace Yanki.Server.Hosting;

/// <summary>
/// The host's part of the <c>Yanki:Cluster</c> validation, which <see cref="ValidateClusterOptions"/> cannot
/// do because it does not see the other sections. Runs at start (<c>ValidateOnStart</c>) and in
/// <c>yanki config validate</c> / <c>doctor</c>, on a node that runs the mesh listener only:
/// <list type="bullet">
/// <item>on an api node (the only role that publishes to the mesh; a search-only node takes requests there and
/// publishes nothing), the catch-up margin exceeds the longest time from making an id to publishing its event, the
/// database command timeout plus the pool wait (SqlClient's <c>Connect Timeout</c>) plus the connect retries
/// (<c>Connect Retry Count</c> × (<c>Connect Retry Interval</c> + <c>Connect Timeout</c>); 0 by the mesh node's
/// default, <see cref="SqlConnectionPoolDefaults"/>), plus the allowed skew for the periodic runs
/// (docs/protocol.md "Mesh (M2)", <see cref="ClusterOptions.CatchUpMarginMs"/>);</item>
/// <item>the mesh port is not one of the client ports;</item>
/// <item>the mesh certificate section names one certificate.</item>
/// </list>
/// </summary>
internal sealed class ValidateClusterHosting(
    HostingPlan plan,
    IOptions<DatabaseOptions> database,
    IOptions<ServerOptions> server) : IValidateOptions<ClusterOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, ClusterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!plan.MeshListener)
        {
            return ValidateOptionsResult.Skip;
        }

        var failures = new List<string>();
        if (plan.JoinsBroadcast)
        {
            ValidateMargin(options, failures);
        }

        ValidatePorts(options, failures);
        ValidateCertificate(options.Certificate, failures);

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>
    /// The longest time, in milliseconds, between making an id and publishing its event that the database
    /// settings allow, or null when it is unbounded or unknown.
    /// </summary>
    public static long? WriteWindowMs(DatabaseOptions database)
    {
        ArgumentNullException.ThrowIfNull(database);

        if (SqlConnectionPoolDefaults.Connect(database.ConnectionString) is not { } connect || connect.TimeoutSeconds == 0)
        {
            return null;
        }

        long retries = (long)connect.RetryCount * (connect.RetryIntervalSeconds + connect.TimeoutSeconds);
        return (database.CommandTimeoutSeconds + (long)connect.TimeoutSeconds + retries) * 1_000;
    }

    private void ValidateMargin(ClusterOptions options, List<string> failures)
    {
        DatabaseOptions db;
        try
        {
            db = database.Value;
        }
        catch (OptionsValidationException)
        {
            // Yanki:Database reports its own failures.
            return;
        }

        if (string.IsNullOrWhiteSpace(db.ConnectionString) ||
            SqlConnectionPoolDefaults.ConnectTimeoutSeconds(db.ConnectionString) is null)
        {
            return;
        }

        var window = WriteWindowMs(db);
        if (window is null)
        {
            failures.Add(
                "Yanki:Database:ConnectionString sets 'Connect Timeout=0' (wait forever for a pooled connection); " +
                "a mesh node needs a bounded wait below Yanki:Cluster:CatchUpMarginMs.");
            return;
        }

        var required = window.Value + options.MaxClockSkewMs;
        if (options.CatchUpMarginMs <= required)
        {
            failures.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"Yanki:Cluster:CatchUpMarginMs ({options.CatchUpMarginMs}) must be larger than Yanki:Database:CommandTimeoutSeconds plus the connection string's Connect Timeout (the pool wait) plus Connect Retry Count x (Connect Retry Interval + Connect Timeout) plus Yanki:Cluster:MaxClockSkewMs: {required} ms. Raise the margin or lower the timeouts and retries."));
        }
    }

    private void ValidatePorts(ClusterOptions options, List<string> failures)
    {
        foreach (var url in server.Value.Urls)
        {
            int port;
            try
            {
                port = MeshListener.PortOf(url);
            }
            catch (FormatException)
            {
                continue;
            }

            if (port == options.MeshPort)
            {
                failures.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Yanki:Cluster:MeshPort {options.MeshPort} is also a client port (Yanki:Server:Urls entry '{url}'); the mesh needs a port of its own."));
            }
        }
    }

    private static void ValidateCertificate(CertificateOptions certificate, List<string> failures)
    {
        const string Section = MeshCertificate.Section;
        switch (certificate.Source)
        {
            case CertificateSource.Store:
                if (string.IsNullOrWhiteSpace(certificate.Thumbprint) && string.IsNullOrWhiteSpace(certificate.Subject))
                {
                    failures.Add($"{Section}:Source is 'Store' but neither Thumbprint nor Subject is set.");
                }

                if (!Enum.TryParse<StoreLocation>(certificate.StoreLocation, ignoreCase: true, out _))
                {
                    failures.Add($"{Section}:StoreLocation '{certificate.StoreLocation}' is invalid. Use 'LocalMachine' or 'CurrentUser'.");
                }

                break;

            case CertificateSource.Pfx:
                if (string.IsNullOrWhiteSpace(certificate.PfxPath) ||
                    !Path.IsPathFullyQualified(Environment.ExpandEnvironmentVariables(certificate.PfxPath.Trim())))
                {
                    failures.Add($"{Section}:PfxPath must be a fully qualified path when Source is 'Pfx'.");
                }

                break;

            default:
                // DevCert is refused by ValidateClusterOptions already.
                break;
        }
    }
}
