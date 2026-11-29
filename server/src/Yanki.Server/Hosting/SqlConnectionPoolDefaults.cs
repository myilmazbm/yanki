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
/// (<c>ReplayMaxConcurrentReads</c>, 32) plus room for sends, HTTP and background work. The reconnect-wave
/// measurement (docs/realtime.md) confirmed the replay part: its peak SQL connections equal the replay read
/// limit. It did not simulate the Hello's session lookup, so the Hello part stays a bound until the lab run
/// (m2-e2e) measures it. An idle pooled connection costs the server a session, not a worker.</para>
/// <para><c>Connect Timeout</c> = <see cref="MeshConnectTimeoutSeconds"/> and <c>Connect Retry Count</c> = 0 on a
/// mesh node only. In SqlClient the connect timeout also bounds the wait for a free pooled connection, and the idle
/// connection resiliency (SqlClient's default: one retry after <c>Connect Retry Interval</c>, 10 s) would add a
/// reconnect to a write; so the longest time between making a message id and publishing its event is at most
/// <c>CommandTimeoutSeconds</c> + <c>Connect Timeout</c> + <c>Connect Retry Count</c> × (<c>Connect Retry
/// Interval</c> + <c>Connect Timeout</c>), and the catch-up margin must exceed it plus the allowed skew
/// (<see cref="ValidateClusterHosting"/>). With the defaults: 5 s + 4 s + 0 + 0.5 s allowed skew &lt; 10 s. A
/// connection string that sets the retry keywords keeps them, and the window grows by them. The server never
/// retries a write that made an id with the same id (a send whose write failed is answered UNAVAILABLE; the
/// client's retry is a new write with a new id). A single node keeps SqlClient's defaults: it runs no catch-up,
/// and M1 behaves as before.</para>
/// </remarks>
internal static class SqlConnectionPoolDefaults
{
    /// <summary>Default <c>Max Pool Size</c> (provisional, see remarks).</summary>
    public const int DefaultMaxPoolSize = 400;

    /// <summary>Default <c>Connect Timeout</c> of a mesh node, in seconds.</summary>
    public const int MeshConnectTimeoutSeconds = 4;

    /// <summary>Default <c>Connect Retry Count</c> of a mesh node (SqlClient's own default is 1).</summary>
    public const int MeshConnectRetryCount = 0;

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

        if (meshNode && !builder.ShouldSerialize("Connect Retry Count"))
        {
            builder.ConnectRetryCount = MeshConnectRetryCount;
            changed = true;
        }

        return changed ? builder.ConnectionString : connectionString;
    }

    /// <summary>The <c>Connect Timeout</c> of <paramref name="connectionString"/> in seconds (0 = unbounded), or null when it does not parse.</summary>
    public static int? ConnectTimeoutSeconds(string connectionString) =>
        Connect(connectionString)?.TimeoutSeconds;

    /// <summary>
    /// The connect settings of <paramref name="connectionString"/>: <c>Connect Timeout</c> (0 = unbounded),
    /// <c>Connect Retry Count</c> and <c>Connect Retry Interval</c> in seconds, or null when it does not parse.
    /// </summary>
    public static (int TimeoutSeconds, int RetryCount, int RetryIntervalSeconds)? Connect(string connectionString)
    {
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString);
            return (builder.ConnectTimeout, builder.ConnectRetryCount, builder.ConnectRetryInterval);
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
                $"Max Pool Size {builder.MaxPoolSize}, Connect Timeout {builder.ConnectTimeout} s, Connect Retry Count {builder.ConnectRetryCount}");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            return "connection string does not parse";
        }
    }
}
