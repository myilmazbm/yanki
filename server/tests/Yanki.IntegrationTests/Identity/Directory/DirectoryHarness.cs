using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;
using Yanki.Data;
using Yanki.Identity.Directory;
using Yanki.Identity.Directory.Ldap;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.Directory;

/// <summary>
/// The directory area as the production registration wires it (<c>DirectoryRegistration</c>), on the
/// fixture's database, with the LDAP wire, the session revoker and the key ring replaced by fakes.
/// </summary>
internal sealed class DirectoryHarness : IAsyncDisposable
{
    public const string HomeDomain = "yanki.test";

    private readonly ServiceProvider _services;

    public DirectoryHarness(YankiDatabaseFixture fixture, IDictionary<string, string?>? settings = null)
    {
        Fixture = fixture;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? new Dictionary<string, string?>()).Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton<TimeProvider>(fixture.Clock);
        services.AddSingleton(fixture.Resolve<SqlConnectionSource>());
        services.AddSingleton(fixture.Resolve<IJobQueue>());
        services.AddSingleton<ILdapConnector>(Directory);
        services.AddSingleton<ISessionRevoker>(Revoker);
        services.AddSingleton<ISecretProtector>(new ReversingSecretProtector());
        DirectoryRegistration.AddServices(services, configuration);
        _services = services.BuildServiceProvider();
    }

    public YankiDatabaseFixture Fixture { get; }

    public FakeDirectory Directory { get; } = new();

    public RecordingRevoker Revoker { get; } = new();

    public T Get<T>()
        where T : notnull => _services.GetRequiredService<T>();

    public DirectorySyncer Syncer => Get<DirectorySyncer>();

    public DirectoryStore Store => Get<DirectoryStore>();

    public IDirectoryUserResolver Resolver => Get<IDirectoryUserResolver>();

    public IDirectoryCredentialVerifier Verifier => Get<IDirectoryCredentialVerifier>();

    public IDoctorCheck AdCheck => _services.GetServices<IDoctorCheck>().Single(c => c.Name == "ad");

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    /// <summary>A minimal valid Active Directory configuration.</summary>
    public static string Config(string suffix = "corp.example", string? adminGroupDn = null, string? extra = null) =>
        "{\"domain\":\"corp.example\",\"servers\":[\"dc1.corp.example\",\"dc2.corp.example\"],\"baseDn\":\"DC=corp,DC=example\"," +
        $"\"upnSuffixes\":[\"{suffix}\"]" +
        (adminGroupDn is null ? string.Empty : $",\"adminGroupDn\":\"{adminGroupDn}\"") +
        (extra is null ? string.Empty : "," + extra) + "}";

    /// <summary>Inserts an identity source and returns its id.</summary>
    public async Task<Guid> CreateSourceAsync(string config, bool enabled = true, IdentitySourceKind kind = IdentitySourceKind.ActiveDirectory)
    {
        Guid id = Guid.NewGuid();
        await using SqlConnection connection = await Fixture.OpenAsync(CancellationToken.None);
        await using var command = new SqlCommand(
            """
            INSERT INTO identity_sources (id, kind, name, home_domain, config, enabled, created_at, updated_at)
            VALUES (@id, @kind, @name, @hd, @config, @enabled, SYSUTCDATETIME(), SYSUTCDATETIME());
            """,
            connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
        command.Parameters.Add("@kind", SqlDbType.TinyInt).Value = (byte)kind;
        command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = "source-" + id.ToString("N")[..8];
        command.Parameters.Add("@hd", SqlDbType.NVarChar, 255).Value = HomeDomain;
        command.Parameters.Add("@config", SqlDbType.NVarChar, -1).Value = config;
        command.Parameters.Add("@enabled", SqlDbType.Bit).Value = enabled;
        await command.ExecuteNonQueryAsync(CancellationToken.None);
        return id;
    }

    /// <summary>A UPN suffix no other test of the class uses.</summary>
    public static string NewSuffix() => "t" + Guid.NewGuid().ToString("N")[..8] + ".example";

    /// <summary>Disables every Active Directory source, so lookups across "all sources" see only the test's own.</summary>
    public async Task DisableAllSourcesAsync()
    {
        await using SqlConnection connection = await Fixture.OpenAsync(CancellationToken.None);
        await using var command = new SqlCommand("UPDATE identity_sources SET enabled = 0 WHERE kind = 1;", connection);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    /// <summary>The users of a source, by external id.</summary>
    public async Task<Dictionary<string, DbUser>> UsersAsync(Guid sourceId)
    {
        await using SqlConnection connection = await Fixture.OpenAsync(CancellationToken.None);
        await using var command = new SqlCommand(
            "SELECT id, external_id, user_name, sid, upn, state, is_org_admin, updated_at FROM users WHERE identity_source_id = @src;",
            connection);
        command.Parameters.Add("@src", SqlDbType.UniqueIdentifier).Value = sourceId;
        var users = new Dictionary<string, DbUser>(StringComparer.OrdinalIgnoreCase);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(CancellationToken.None);
        while (await reader.ReadAsync(CancellationToken.None))
        {
            users[reader.GetString(1)] = new DbUser(
                reader.GetGuid(0),
                reader.GetString(2),
                await reader.IsDBNullAsync(3, CancellationToken.None) ? null : reader.GetString(3),
                await reader.IsDBNullAsync(4, CancellationToken.None) ? null : reader.GetString(4),
                (UserState)reader.GetByte(5),
                reader.GetBoolean(6),
                reader.GetDateTime(7));
        }

        return users;
    }

    /// <summary>The data of the latest sync report of a source.</summary>
    public async Task<string?> LatestReportAsync(Guid sourceId) =>
        (await Store.LatestReportAsync(sourceId, CancellationToken.None))?.Data;

    /// <summary>Inserts a live session for a user, as the sessions area would.</summary>
    public async Task AddSessionAsync(Guid userId)
    {
        await using SqlConnection connection = await Fixture.OpenAsync(CancellationToken.None);
        await using var command = new SqlCommand(
            """
            INSERT INTO sessions (id, user_id, device_id, token_hash, issued_at, expires_at, last_seen_at, auth_method)
            VALUES (NEWID(), @user, NULL, @hash, @now, DATEADD(day, 30, @now), @now, 1);
            """,
            connection);
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        command.Parameters.Add("@hash", SqlDbType.NVarChar, 88).Value = Guid.NewGuid().ToString("N");
        command.Parameters.Add("@now", SqlDbType.DateTime2).Value = Fixture.Clock.GetUtcNow().UtcDateTime;
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }
}

/// <summary>A users row as the tests check it.</summary>
internal sealed record DbUser(Guid Id, string UserName, string? Sid, string? Upn, UserState State, bool IsOrgAdmin, DateTime UpdatedAt);
