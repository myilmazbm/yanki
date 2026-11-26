using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Transactions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;
using Yanki.Data;
using Yanki.Identity;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Identity.SignIn;
using Yanki.Server;
using Yanki.Server.Hosting;

namespace Yanki.IntegrationTests.Identity.Admin;

/// <summary>
/// The real yanki composition root on an in-memory server and a throw-away database, with the parts
/// other packages own replaced by fakes: the <c>YankiSession</c> scheme (m1-sessions) reads the test
/// principal from a header, and the config handler, sync trigger and revoker stand in for
/// m1-directory and m1-sessions. Everything of m1-admin (Authz, endpoints, SQL, audit) is real.
/// </summary>
public sealed class AdminHostFixture : IAsyncLifetime
{
    /// <summary>Header the fake session scheme reads: <c>&lt;user id&gt;;&lt;0|1 = principal.IsOrgAdmin&gt;</c>.</summary>
    public const string SessionHeader = "X-Test-Session";

    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "yanki-tests", "data-" + Guid.NewGuid().ToString("N"));

    private WebApplication? _app;

    static AdminHostFixture() => YankiTestEnvironment.Ensure();

    public YankiDatabaseFixture Database { get; } = new();

    public FakeConfigHandler ConfigHandler { get; } = new();

    public FakeSyncTrigger SyncTrigger { get; } = new();

    public SqlFakeRevoker Revoker { get; private set; } = null!;

    /// <summary>
    /// What <c>SessionAdmin</c> logs. The product host routes logging through Serilog, which ignores
    /// added providers, so its one logger is replaced with a capturing one.
    /// </summary>
    internal CapturingLoggerProvider SessionAdminLog { get; } = new();

    public IServiceProvider Services => _app?.Services ?? throw new InvalidOperationException("The admin host is not running.");

    public async Task InitializeAsync()
    {
        await Database.InitializeAsync();
        if (YankiDatabaseFixture.SkipDatabaseTests)
        {
            return;
        }

        System.IO.Directory.CreateDirectory(_dataDirectory);
        var arguments = new HostStartupArguments(
            ConfigFile: null,
            Roles: null,
            Urls: ["http://127.0.0.1:0"],
            Settings:
            [
                $"Yanki:Database:ConnectionString={Database.ConnectionString}",
                "Yanki:Database:MigrateOnStartup=false",
                "Yanki:Realtime:AllowDevTokens=false",
                "Yanki:Server:AllowInsecureHttp=true",
                "Yanki:Server:Certificate:Source=DevCert",
            ],
            // Production: request binding failures answer 400 instead of throwing (Development's
            // ThrowOnBadRequest), exactly as on a real node.
            HostSettings: ["--environment", "Production"])
        {
            DataDirectory = _dataDirectory,
        };

        var builder = YankiHostFactory.CreateBuilder(arguments);
        builder.WebHost.UseTestServer();
        Modules.AddModules(builder);

        // Last registrations win over whatever the other areas register once they are merged.
        builder.Services.AddSingleton<IIdentitySourceConfigHandler>(ConfigHandler);
        builder.Services.AddSingleton<IDirectorySyncTrigger>(SyncTrigger);
        builder.Services.AddSingleton<ILogger<Yanki.Identity.Admin.SessionAdmin>>(
            new CapturedLogger<Yanki.Identity.Admin.SessionAdmin>(SessionAdminLog));
        builder.Services.AddSingleton<SqlFakeRevoker>();
        builder.Services.AddSingleton<ISessionRevoker>(services => services.GetRequiredService<SqlFakeRevoker>());
        builder.Services.PostConfigure<AuthenticationOptions>(static options =>
        {
            if (options.SchemeMap.TryGetValue(IdentityAuthenticationSchemes.Session, out AuthenticationSchemeBuilder? scheme))
            {
                scheme.HandlerType = typeof(HeaderSessionHandler);
            }
            else
            {
                options.AddScheme<HeaderSessionHandler>(IdentityAuthenticationSchemes.Session, displayName: null);
            }
        });

        _app = builder.Build();
        YankiHostFactory.ValidateStartup(_app);
        YankiHostFactory.ConfigureApplication(_app);
        Modules.MapModules(_app);
        await _app.StartAsync(CancellationToken.None);
        Revoker = _app.Services.GetRequiredService<SqlFakeRevoker>();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
        }

        await Database.DisposeAsync();
        try
        {
            System.IO.Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    /// <summary>A client whose requests carry the given session, or none.</summary>
    public HttpClient Client(Guid? userId, bool principalIsOrgAdmin)
    {
        HttpClient client = (_app ?? throw new InvalidOperationException("The admin host is not running.")).GetTestServer().CreateClient();
        if (userId is { } id)
        {
            client.DefaultRequestHeaders.Add(SessionHeader, $"{id:D};{(principalIsOrgAdmin ? 1 : 0)}");
        }

        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    /// <summary>Creates an active user; with <paramref name="orgAdmin"/> the directory flag is set too.</summary>
    public async Task<Guid> CreateUserAsync(bool orgAdmin, CancellationToken cancellationToken)
    {
        Guid id = (await Database.CreateUsersAsync(1, "admin-" + Guid.NewGuid().ToString("N")[..12] + "-", cancellationToken))[0];
        if (orgAdmin)
        {
            await ExecuteAsync("UPDATE users SET is_org_admin = 1 WHERE id = @id;", cancellationToken, new SqlParameter("@id", id));
        }

        return id;
    }

    /// <summary>An administrator client: a user with org_admin in the database and in the session.</summary>
    public async Task<(HttpClient Client, Guid UserId)> AdminAsync(CancellationToken cancellationToken)
    {
        Guid id = await CreateUserAsync(orgAdmin: true, cancellationToken);
        return (Client(id, principalIsOrgAdmin: true), id);
    }

    /// <summary>Inserts an active session for <paramref name="userId"/> and returns its id.</summary>
    public async Task<Guid> CreateSessionAsync(Guid userId, CancellationToken cancellationToken, TimeSpan? expiresIn = null)
    {
        Guid id = Guid.NewGuid();
        DateTime now = DateTime.UtcNow;
        await ExecuteAsync(
            """
            INSERT INTO sessions (id, user_id, device_id, token_hash, issued_at, expires_at, last_seen_at, ip_address, user_agent, auth_method, revoked_at)
            VALUES (@id, @user, NULL, @hash, @now, @expires, @now, '192.0.2.10', 'test-agent', 3, NULL);
            """,
            cancellationToken,
            new SqlParameter("@id", id),
            new SqlParameter("@user", userId),
            new SqlParameter("@hash", Convert.ToBase64String(Guid.NewGuid().ToByteArray())),
            new SqlParameter("@now", SqlDbType.DateTime2) { Value = now },
            new SqlParameter("@expires", SqlDbType.DateTime2) { Value = now + (expiresIn ?? TimeSpan.FromDays(1)) });
        return id;
    }

    /// <summary>Audit rows written by <paramref name="actorId"/> (null: by nobody, i.e. the CLI), oldest first.</summary>
    public async Task<IReadOnlyList<AuditRow>> AuditByAsync(Guid? actorId, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await Database.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            actorId is null
                ? "SELECT action, target_type, target_id, actor_name, ip_address, data FROM audit_logs WHERE actor_id IS NULL ORDER BY id;"
                : "SELECT action, target_type, target_id, actor_name, ip_address, data FROM audit_logs WHERE actor_id = @actor ORDER BY id;",
            connection);
        if (actorId is { } actor)
        {
            command.Parameters.AddWithValue("@actor", actor);
        }

        var rows = new List<AuditRow>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(ReadAuditRow(reader));
        }

        return rows;
    }

    private static AuditRow ReadAuditRow(SqlDataReader reader) => new(
        reader.GetString(0),
        reader.IsDBNull(1) ? null : reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5));

    public async Task ExecuteAsync(string sql, CancellationToken cancellationToken, params SqlParameter[] parameters)
    {
        await using SqlConnection connection = await Database.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>One <c>audit_logs</c> row as the tests read it.</summary>
public sealed record AuditRow(string Action, string? TargetType, string? TargetId, string? ActorName, string? IpAddress, string? Data);

/// <summary>
/// Stands in for the m1-sessions scheme: authenticates from <see cref="AdminHostFixture.SessionHeader"/>
/// and attaches the <see cref="SessionPrincipal"/> the way the real handler does.
/// </summary>
internal sealed class HeaderSessionHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? value = Request.Headers[AdminHostFixture.SessionHeader];
        if (string.IsNullOrEmpty(value))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        string[] parts = value.Split(';');
        var principal = new SessionPrincipal(
            Guid.NewGuid(),
            Guid.Parse(parts[0], CultureInfo.InvariantCulture),
            "yanki.test",
            DeviceId: null,
            "Test User",
            IsOrgAdmin: parts[1] == "1");
        Context.SetSessionPrincipal(principal);

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, principal.UserId.ToString("D"))], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}

/// <summary>
/// An Active Directory config handler shaped like the real one: <c>server</c> is required, a
/// <c>bindPassword</c> is stored only "protected" (as <c>bindPasswordProtected</c>), an absent one is
/// carried over, and <see cref="Redact"/> removes it and says whether it is set.
/// </summary>
public sealed class FakeConfigHandler : IIdentitySourceConfigHandler
{
    public const string ProtectedPrefix = "fake-protected:";

    public IdentitySourceKind Kind => IdentitySourceKind.ActiveDirectory;

    /// <summary>Runs inside <see cref="PrepareAsync"/>, to simulate a concurrent change.</summary>
    public Func<Task>? OnPrepare { get; set; }

    public async ValueTask<IdentitySourceConfigResult> PrepareAsync(JsonElement input, string? existingConfig, CancellationToken cancellationToken)
    {
        if (OnPrepare is { } onPrepare)
        {
            await onPrepare();
        }

        JsonObject config = JsonNode.Parse(input.GetRawText())!.AsObject();
        if (config["server"] is not JsonValue server || string.IsNullOrEmpty(server.GetValue<string>()))
        {
            return new IdentitySourceConfigResult(null, ["server is required."]);
        }

        if (config["bindPassword"] is JsonValue password)
        {
            config.Remove("bindPassword");
            config["bindPasswordProtected"] = ProtectedPrefix + Convert.ToHexString(Encoding.UTF8.GetBytes(password.GetValue<string>()));
        }
        else if (existingConfig is not null && JsonNode.Parse(existingConfig)?["bindPasswordProtected"] is JsonValue kept)
        {
            config["bindPasswordProtected"] = kept.GetValue<string>();
        }

        config.Remove("bindPasswordSet");
        return new IdentitySourceConfigResult(config.ToJsonString(), []);
    }

    public string Redact(string storedConfig)
    {
        JsonObject config = JsonNode.Parse(storedConfig)!.AsObject();
        bool set = config.Remove("bindPasswordProtected");
        config["bindPasswordSet"] = set;
        return config.ToJsonString();
    }
}

/// <summary>Records sync requests; ids in <see cref="Unknown"/> are refused like a missing source.</summary>
public sealed class FakeSyncTrigger : IDirectorySyncTrigger
{
    public ConcurrentQueue<Guid> Requests { get; } = new();

    public ConcurrentDictionary<Guid, bool> Unknown { get; } = new();

    public bool SawAmbientTransaction { get; private set; }

    public ValueTask<Guid> RequestSyncAsync(Guid identitySourceId, CancellationToken cancellationToken)
    {
        SawAmbientTransaction = Transaction.Current is not null;
        if (Unknown.ContainsKey(identitySourceId))
        {
            throw new KeyNotFoundException("No such identity source.");
        }

        Requests.Enqueue(identitySourceId);
        return ValueTask.FromResult(DeterministicJobId(identitySourceId));
    }

    public static Guid DeterministicJobId(Guid identitySourceId)
    {
        byte[] bytes = identitySourceId.ToByteArray();
        bytes[0] ^= 0xFF;
        return new Guid(bytes);
    }
}

/// <summary>
/// A revoker that writes <c>sessions.revoked_at</c> with plain SqlClient, the way a real
/// implementation would, so the tests see whether its write joins the admin API's transaction.
/// </summary>
public sealed class SqlFakeRevoker(SqlConnectionSource connections) : ISessionRevoker
{
    /// <summary>When set, the revoker writes and then fails, as a crashing implementation would.</summary>
    public bool ThrowAfterWrite { get; set; }

    public bool SawAmbientTransaction { get; private set; }

    public ConcurrentQueue<(Guid Id, SessionRevocationReason Reason)> Calls { get; } = new();

    public async ValueTask<bool> RevokeSessionAsync(Guid sessionId, SessionRevocationReason reason, CancellationToken cancellationToken)
    {
        Calls.Enqueue((sessionId, reason));
        int rows = await WriteAsync("UPDATE sessions SET revoked_at = SYSUTCDATETIME() WHERE id = @id AND revoked_at IS NULL;", sessionId, cancellationToken);
        return rows == 1;
    }

    public async ValueTask<int> RevokeUserSessionsAsync(Guid userId, SessionRevocationReason reason, CancellationToken cancellationToken)
    {
        Calls.Enqueue((userId, reason));
        return await WriteAsync(
            "UPDATE sessions SET revoked_at = SYSUTCDATETIME() WHERE user_id = @id AND revoked_at IS NULL AND expires_at > SYSUTCDATETIME();",
            userId,
            cancellationToken);
    }

    private async Task<int> WriteAsync(string sql, Guid id, CancellationToken cancellationToken)
    {
        SawAmbientTransaction = Transaction.Current is not null;
        int rows;
        await using (SqlConnection connection = await connections.OpenAsync(cancellationToken))
        await using (var command = new SqlCommand(sql, connection))
        {
            command.Parameters.AddWithValue("@id", id);
            rows = await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return ThrowAfterWrite ? throw new InvalidOperationException("Revoker failed after writing.") : rows;
    }
}

/// <summary>An <see cref="ILogger{TCategoryName}"/> that writes to a <see cref="CapturingLoggerProvider"/>.</summary>
internal sealed class CapturedLogger<T>(CapturingLoggerProvider provider) : ILogger<T>
{
    private readonly ILogger _inner = provider.CreateLogger(typeof(T).FullName!);

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => _inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        _inner.Log(logLevel, eventId, state, exception, formatter);
}
