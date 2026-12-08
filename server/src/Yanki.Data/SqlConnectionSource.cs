using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Yanki.Data;

/// <summary>
/// Hands out ADO.NET connections for the paths that do not go through EF: the M2 chat paths, the
/// job queue, the cluster registry, the health check and the migration lock. Those paths need
/// explicit transaction and locking-hint control, so they talk to <see cref="SqlConnection"/>
/// directly; connection pooling is still SqlClient's.
/// </summary>
public sealed class SqlConnectionSource
{
    private readonly DatabaseOptions _options;

    public SqlConnectionSource(IOptions<DatabaseOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;

        var builder = new SqlConnectionStringBuilder(_options.ConnectionString);
        DatabaseName = builder.InitialCatalog;
        SqlLogin = builder.IntegratedSecurity || builder.Authentication != SqlAuthenticationMethod.NotSpecified || builder.UserID.Length == 0
            ? null
            : builder.UserID;
        MasterConnectionString = new SqlConnectionStringBuilder(_options.ConnectionString)
        {
            InitialCatalog = "master",
        }.ConnectionString;
        ProbeConnectionString = new SqlConnectionStringBuilder(_options.ConnectionString)
        {
            // A one-shot diagnostic must report what it finds at once. With the default idle
            // connection resiliency, SqlClient treats "cannot open database" (4060) as transient
            // and sleeps ConnectRetryInterval (10 s) before retrying, which outlasts the doctor's
            // per-check timeout. The hot paths and /readyz keep the configured string.
            ConnectRetryCount = 0,
            Pooling = false,
        }.ConnectionString;

        // SqlClient keys its pools by connection string: a different application name is a pool of its own.
        var sessionCheck = new SqlConnectionStringBuilder(_options.ConnectionString);
        sessionCheck.ApplicationName = sessionCheck.ShouldSerialize("Application Name")
            ? sessionCheck.ApplicationName + SessionCheckApplicationSuffix
            : SessionCheckApplicationName;
        SessionCheckConnectionString = sessionCheck.ConnectionString;
        SessionCheckApplication = sessionCheck.ApplicationName;
        sessionCheck.ConnectRetryCount = 0;
        sessionCheck.Pooling = false;
        SessionCheckProbeConnectionString = sessionCheck.ConnectionString;
    }

    /// <summary><c>Application Name</c> of the session-check pool when the configured string sets none.</summary>
    public const string SessionCheckApplicationName = "Yanki session check";

    /// <summary>Appended to a configured <c>Application Name</c> for the session-check pool.</summary>
    public const string SessionCheckApplicationSuffix = " (session check)";

    /// <summary>
    /// The SQL login of the configured connection string (<c>User ID</c>), or null when the connection logs in with the
    /// process's Windows identity or another authentication method: <c>yanki doctor</c> says whom it tried as.
    /// </summary>
    public string? SqlLogin { get; }

    /// <summary>Initial catalog of the configured connection string.</summary>
    public string DatabaseName { get; }

    /// <summary>The same connection string pointed at <c>master</c>, for server-scoped work.</summary>
    public string MasterConnectionString { get; }

    /// <summary>The Yanki database without connect retries or pooling, for one-shot diagnostics.</summary>
    private string ProbeConnectionString { get; }

    /// <summary>The configured string with the session-check application name (<see cref="OpenSessionCheckAsync"/>).</summary>
    private string SessionCheckConnectionString { get; }

    /// <summary>The session-check string without connect retries or pooling, for <c>yanki doctor</c>.</summary>
    private string SessionCheckProbeConnectionString { get; }

    /// <summary>The <c>Application Name</c> the session-check connections log in with (SQL's <c>APP_NAME()</c>).</summary>
    public string SessionCheckApplication { get; }

    /// <summary>Command timeout, in seconds, from <see cref="DatabaseOptions.CommandTimeoutSeconds"/>.</summary>
    public int CommandTimeoutSeconds => _options.CommandTimeoutSeconds;

    /// <summary>Opens a connection to the Yanki database.</summary>
    public Task<SqlConnection> OpenAsync(CancellationToken cancellationToken) =>
        OpenAsync(_options.ConnectionString, cancellationToken);

    /// <summary>
    /// Opens a connection to the Yanki database from the session-check pool: the same settings as
    /// <see cref="OpenAsync(CancellationToken)"/> on a pool of their own, used only by the session lookup batches and the
    /// session end poll. Those are few and bounded (a handful of connections per node), and every request and every
    /// Hello waits on them; on their own pool a burst on the main pool (a reconnect wave's replays, sends and
    /// <c>/sync</c>) cannot make them queue for a connection.
    /// </summary>
    public Task<SqlConnection> OpenSessionCheckAsync(CancellationToken cancellationToken) =>
        OpenAsync(SessionCheckConnectionString, cancellationToken);

    /// <summary>
    /// Opens an unpooled connection to the Yanki database that does not retry at open, so a
    /// missing database or a refused login is reported immediately. For <c>yanki doctor</c> only;
    /// request paths use <see cref="OpenAsync(CancellationToken)"/>.
    /// </summary>
    public Task<SqlConnection> OpenProbeAsync(CancellationToken cancellationToken) =>
        OpenAsync(ProbeConnectionString, cancellationToken);

    /// <summary>
    /// Opens an unpooled connection with the session-check <c>Application Name</c> that does not retry at open. For
    /// <c>yanki doctor</c> only: a logon trigger or another server rule keyed on <c>APP_NAME()</c> can refuse these
    /// logins while it accepts the main ones, and then every cache-missing lookup and every end poll fails.
    /// </summary>
    public Task<SqlConnection> OpenSessionCheckProbeAsync(CancellationToken cancellationToken) =>
        OpenAsync(SessionCheckProbeConnectionString, cancellationToken);

    /// <summary>Opens a connection to <c>master</c> on the same server.</summary>
    public Task<SqlConnection> OpenMasterAsync(CancellationToken cancellationToken) =>
        OpenAsync(MasterConnectionString, cancellationToken);

    /// <summary>A command on <paramref name="connection"/> with the configured command timeout.</summary>
    internal SqlCommand NewCommand(string sql, SqlConnection connection) =>
        new(sql, connection) { CommandTimeout = CommandTimeoutSeconds };

    private static async Task<SqlConnection> OpenAsync(string connectionString, CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
