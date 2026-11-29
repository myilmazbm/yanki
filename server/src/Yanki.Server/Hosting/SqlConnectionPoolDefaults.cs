using System.Globalization;
using Microsoft.Data.SqlClient;
using Yanki.Data;

namespace Yanki.Server.Hosting;

/// <summary>
/// Host defaults for keywords the operator's <c>Yanki:Database:ConnectionString</c> leaves out. A keyword
/// written in the connection string always wins; only an absent one is filled in.
/// </summary>
/// <remarks>
/// <para><c>Max Pool Size</c> = <see cref="DefaultMaxPoolSize"/> on every node (SqlClient's own default is
/// 100). The size covers the node's concurrent SQL users at a reconnect wave (plan T8): the Hello limit
/// (<c>Yanki:Realtime:HelloMaxConcurrent</c>, 256) plus the replay read limit
/// (<c>ReplayMaxConcurrentReads</c>, 32) plus room for sends, HTTP and background work. It is a provisional
/// value: m2-integration replaces it with one derived from the reconnect-wave measurement of
/// m2-hub-inbound. An idle pooled connection costs the server a session, not a worker.</para>
/// <para><c>Connect Timeout</c> = <see cref="MeshConnectTimeoutSeconds"/> on a mesh node only. In SqlClient
/// it also bounds the wait for a free pooled connection, so the longest time between making a message id
/// and publishing its event is at most <c>CommandTimeoutSeconds</c> + this; the catch-up margin must exceed
/// it (<see cref="ValidateClusterHosting"/>). With the defaults: 5 s + 4 s + 0.5 s allowed skew &lt; 10 s.
/// A single node keeps SqlClient's 15 s: it runs no catch-up, and M1 behaves as before.</para>
/// </remarks>
internal static class SqlConnectionPoolDefaults
{
    /// <summary>Default <c>Max Pool Size</c> (provisional, see remarks).</summary>
    public const int DefaultMaxPoolSize = 400;

    /// <summary>Default <c>Connect Timeout</c> of a mesh node, in seconds.</summary>
    public const int MeshConnectTimeoutSeconds = 4;

    /// <summary>Returns <paramref name="connectionString"/> with the defaults filled in, or unchanged when it does not parse.</summary>
    /// <param name="connectionString">The configured connection string.</param>
    /// <param name="meshNode">True when the node runs the mesh listener.</param>
    /// <returns>The effective connection string.</returns>
    public static string Apply(string connectionString, bool meshNode)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return connectionString;
        }

        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(connectionString);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            // ValidateDatabaseOptions reports it without echoing the string.
            return connectionString;
        }

        var changed = false;
        if (!builder.ShouldSerialize("Max Pool Size"))
        {
            builder.MaxPoolSize = Math.Max(DefaultMaxPoolSize, builder.MinPoolSize);
            changed = true;
        }

        if (meshNode && !builder.ShouldSerialize("Connect Timeout"))
        {
            builder.ConnectTimeout = MeshConnectTimeoutSeconds;
            changed = true;
        }

        return changed ? builder.ConnectionString : connectionString;
    }

    /// <summary>The <c>Connect Timeout</c> of <paramref name="connectionString"/> in seconds (0 = unbounded), or null when it does not parse.</summary>
    public static int? ConnectTimeoutSeconds(string connectionString)
    {
        try
        {
            return new SqlConnectionStringBuilder(connectionString).ConnectTimeout;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Registers the defaults as a post-configuration of <see cref="DatabaseOptions"/>.</summary>
    public static void AddServices(IServiceCollection services, HostingPlan plan)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(plan);

        services.PostConfigure<DatabaseOptions>(options =>
            options.ConnectionString = Apply(options.ConnectionString, plan.MeshListener));
    }

    /// <summary>One-line description for <c>doctor</c>.</summary>
    public static string Describe(string connectionString)
    {
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString);
            return string.Create(
                CultureInfo.InvariantCulture,
                $"Max Pool Size {builder.MaxPoolSize}, Connect Timeout {builder.ConnectTimeout} s");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            return "connection string does not parse";
        }
    }
}
