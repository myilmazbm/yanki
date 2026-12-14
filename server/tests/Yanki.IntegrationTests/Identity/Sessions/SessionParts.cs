using System.Net;
using System.Net.Sockets;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Domain;
using Yanki.Core.Sessions;
using Yanki.Data;
using Yanki.Identity.Sessions;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.Sessions;

/// <summary>
/// The sessions area assembled by hand over one database, with its own fake clock and a closer that
/// records what it is asked, so a test can drive the poll, the writer and time itself.
/// </summary>
internal sealed class SessionParts
{
    public SessionParts(string connectionString, Action<SessionOptions>? configure = null)
    {
        var options = new SessionOptions();
        configure?.Invoke(options);
        Options = options;
        IOptions<SessionOptions> wrapped = Microsoft.Extensions.Options.Options.Create(options);

        Connections = new SqlConnectionSource(Microsoft.Extensions.Options.Options.Create(new DatabaseOptions
        {
            ConnectionString = connectionString,
            CommandTimeoutSeconds = 30,
        }));
        Store = new SqlSessionStore(Connections);
        Cache = new SessionCache(wrapped, Clock);
        Activity = new SessionActivityQueue();
        Lookups = new SessionLookupBatcher(Store, wrapped, Clock);
        Authenticator = new SessionAuthenticator(Lookups, Cache, Activity, wrapped, Clock);
        Issuer = new SessionIssuer(Store, wrapped, Clock, NullLogger<SessionIssuer>.Instance);
        Dispatcher = new SessionEndDispatcher(Cache, [Closer]);
        Revoker = new SessionRevoker(Store, Dispatcher, Clock, NullLogger<SessionRevoker>.Instance, new Yanki.Data.Push.SqlPushSubscriptionStore(Connections));
        Poller = new SessionEndPoller(Store, Cache, Dispatcher, wrapped, Clock, NullLogger<SessionEndPoller>.Instance);
        Writer = new SessionActivityWriter(Activity, Store, wrapped, Clock, NullLogger<SessionActivityWriter>.Instance);
        Sweeper = new SessionSweeper(Store, wrapped, Clock, NullLogger<SessionSweeper>.Instance);
    }

    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);

    public SessionOptions Options { get; }

    public SqlConnectionSource Connections { get; }

    public SqlSessionStore Store { get; }

    public SessionCache Cache { get; }

    public SessionActivityQueue Activity { get; }

    public SessionLookupBatcher Lookups { get; }

    public SessionAuthenticator Authenticator { get; }

    public SessionIssuer Issuer { get; }

    public RecordingCloser Closer { get; } = new();

    public SessionEndDispatcher Dispatcher { get; }

    public SessionRevoker Revoker { get; }

    public SessionEndPoller Poller { get; }

    public SessionActivityWriter Writer { get; }

    public SessionSweeper Sweeper { get; }

    public ValueTask<IssuedSession> IssueAsync(Guid userId, CancellationToken cancellationToken) =>
        Issuer.IssueAsync(new SessionIssueRequest(userId, SessionAuthMethod.LdapBind, null, IPAddress.Parse("192.0.2.10"), "probe/1.0"), cancellationToken);

    /// <summary>
    /// Lets the authenticator look sessions up without a successful end poll, for parts whose
    /// database never answers; parts on a real database run <see cref="SessionEndPoller.PollOnceAsync"/>.
    /// </summary>
    public void MarkPolled() => Cache.MarkPollSucceeded(Clock.GetTimestamp());

    public ValueTask<SessionPrincipal?> AuthenticateAsync(string token, CancellationToken cancellationToken) =>
        Authenticator.AuthenticateAsync(SessionCredential.Bearer(token), cancellationToken);

    /// <summary>Reads one column of one session row.</summary>
    public static async Task<T?> SessionColumnAsync<T>(YankiDatabaseFixture fixture, Guid sessionId, string column, CancellationToken cancellationToken) =>
        await fixture.ScalarAsync<T>($"SELECT {column} FROM sessions WHERE id = @id;", cancellationToken, new SqlParameter("@id", sessionId));

    /// <summary>Runs one statement against the fixture database.</summary>
    public static async Task<int> ExecuteAsync(YankiDatabaseFixture fixture, string sql, CancellationToken cancellationToken, params SqlParameter[] parameters)
    {
        await using SqlConnection connection = await fixture.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
        command.Parameters.AddRange(parameters);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>An <see cref="ISessionConnectionCloser"/> that records every call.</summary>
internal sealed class RecordingCloser : ISessionConnectionCloser
{
    private readonly List<(Guid SessionId, SessionEndReason Reason)> _calls = [];
    private readonly Lock _gate = new();

    public IReadOnlyList<(Guid SessionId, SessionEndReason Reason)> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    public IReadOnlyList<SessionEndReason> ReasonsFor(Guid sessionId) =>
        [.. Calls.Where(c => c.SessionId == sessionId).Select(c => c.Reason)];

    public int CloseSessions(IReadOnlySet<Guid> sessionIds, SessionEndReason reason)
    {
        lock (_gate)
        {
            _calls.AddRange(sessionIds.Select(id => (id, reason)));
        }

        return 0;
    }
}

/// <summary>
/// A TCP endpoint that accepts connections and never answers, so a SQL client hangs in its
/// pre-login: the shape of a database that is reachable but stuck.
/// </summary>
internal sealed class SilentSqlEndpoint : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public SilentSqlEndpoint() => _listener.Start();

    public string ConnectionString =>
        $"Data Source=tcp:127.0.0.1,{((IPEndPoint)_listener.LocalEndpoint).Port};Initial Catalog=yanki;Integrated Security=true;Encrypt=false;Connect Timeout=60;Pooling=false;ConnectRetryCount=0";

    public void Dispose() => _listener.Dispose();
}
