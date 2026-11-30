using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Data;
using Yanki.Core.Text;
using Yanki.Data;
using Yanki.Data.Users;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Users;

/// <summary>
/// The directory against a real SQL Server (docs/protocol.md "Kullanıcı dizini"; the <c>users_directory</c> flow waits
/// for m3-integration): resolve of known, unknown and inactive users; search of active users only, by the folded name or
/// UPN; and how a change made by any writer reaches the node's search index.
/// </summary>
public sealed class UserDirectoryTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private SqlUserDirectory Directory => fixture.Resolve<SqlUserDirectory>();

    [RequiresSqlServerFact]
    public async Task Resolve_returns_every_existing_user_active_or_not_and_leaves_unknown_ids_out()
    {
        UserDirectorySql.Row bob = new(Guid.NewGuid(), "Bora Kaya", "bob@corp.example");
        UserDirectorySql.Row dave = new(Guid.NewGuid(), "Cavit Er", null, State: 1);
        UserDirectorySql.Row gone = new(Guid.NewGuid(), "Eski Kullanıcı", "gone@corp.example", State: 2);
        await UserDirectorySql.InsertAsync(fixture, [bob, dave, gone], Ct);

        IReadOnlyList<DirectoryUserRecord> users = await Directory.ResolveAsync([bob.Id, dave.Id, gone.Id, Guid.NewGuid()], Ct);

        Assert.Equal(
            new[]
            {
                new DirectoryUserRecord(bob.Id, "Bora Kaya", "bob@corp.example", true),
                new DirectoryUserRecord(dave.Id, "Cavit Er", null, false),
                new DirectoryUserRecord(gone.Id, "Eski Kullanıcı", "gone@corp.example", false),
            }.OrderBy(u => u.Id),
            users.OrderBy(u => u.Id));
        Assert.Same(fixture.Resolve<IUserDirectory>(), Directory);
    }

    [RequiresSqlServerFact]
    public async Task Search_finds_active_users_by_folded_name_or_upn_in_the_protocol_order()
    {
        UserDirectorySql.Row cagla = new(Guid.NewGuid(), "Çağla Şen", "cagla.sen@corp.example");
        UserDirectorySql.Row carol = new(Guid.NewGuid(), "Carol Demir", "carol@corp.example");
        UserDirectorySql.Row cavit = new(Guid.NewGuid(), "Cavit Er", "cavit@corp.example", State: 1);
        await UserDirectorySql.InsertAsync(fixture, [cagla, carol, cavit], Ct);
        Directory.Invalidate();

        Assert.Equal([cagla.Id, carol.Id], await SearchAsync("ca"));
        Assert.Equal([cagla.Id], await SearchAsync("ÇAĞL"));
        Assert.Equal([cagla.Id], await SearchAsync("cagla.s"));
        Assert.Empty(await SearchAsync("cavit"));
    }

    [RequiresSqlServerFact]
    public async Task A_change_by_any_writer_is_searchable_after_the_probe_interval_or_an_invalidation()
    {
        string marker = "zq" + Guid.NewGuid().ToString("N")[..8];
        UserDirectorySql.Row first = new(Guid.NewGuid(), marker + " Bir", null);
        await UserDirectorySql.InsertAsync(fixture, [first], Ct);
        fixture.Clock.Advance(SqlUserDirectory.ProbeInterval);
        Assert.Equal([first.Id], await SearchAsync(marker));

        // A rename and a new user, written past the directory: within the interval the confirmed view answers.
        UserDirectorySql.Row second = new(Guid.NewGuid(), marker + " İki", "iki@corp.example");
        await UserDirectorySql.InsertAsync(fixture, [second], Ct);
        await UserDirectorySql.ExecuteAsync(
            fixture, "UPDATE dbo.users SET display_name = @name WHERE id = @id;", Ct,
            new SqlParameter("@name", "Yeni Ad"), new SqlParameter("@id", first.Id));
        Assert.Equal([first.Id], await SearchAsync(marker));

        fixture.Clock.Advance(SqlUserDirectory.ProbeInterval);
        Assert.Equal([second.Id], await SearchAsync(marker));
        Assert.Equal([first.Id], await SearchAsync("yeni ad"));

        // A deactivation, seen at once after an invalidation.
        await UserDirectorySql.ExecuteAsync(fixture, "UPDATE dbo.users SET state = 1 WHERE id = @id;", Ct, new SqlParameter("@id", second.Id));
        Directory.Invalidate();
        Assert.Empty(await SearchAsync(marker));
    }

    [RequiresSqlServerFact]
    public async Task Bots_are_resolved_but_not_searched_and_a_change_of_the_flag_is_noticed()
    {
        string marker = "zb" + Guid.NewGuid().ToString("N")[..8];
        UserDirectorySql.Row bot = new(Guid.NewGuid(), marker + " Bot", null, IsBot: true);
        UserDirectorySql.Row person = new(Guid.NewGuid(), marker + " Kişi", null);
        await UserDirectorySql.InsertAsync(fixture, [bot, person], Ct);
        Directory.Invalidate();

        Assert.Equal([person.Id], await SearchAsync(marker));
        IReadOnlyList<DirectoryUserRecord> resolved = await Directory.ResolveAsync([bot.Id], Ct);
        Assert.Equal([new DirectoryUserRecord(bot.Id, marker + " Bot", null, true)], resolved);

        // Only the flag changes, written past the directory: the probe notices it once the interval has passed.
        await UserDirectorySql.ExecuteAsync(
            fixture, "UPDATE dbo.users SET is_bot = 0 WHERE id = @id;", Ct, new SqlParameter("@id", bot.Id));
        fixture.Clock.Advance(SqlUserDirectory.ProbeInterval);
        Assert.Equal([bot.Id, person.Id], await SearchAsync(marker));
    }

    [RequiresSqlServerFact]
    public async Task After_a_failed_refresh_searches_fail_at_once_until_the_retry_delay_has_passed()
    {
        // A database that does not exist: opening it fails with 4060, a transient error. No pool, no connect retry.
        var missing = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = "YankiMissing" + Guid.NewGuid().ToString("N"),
            ConnectRetryCount = 0,
            Pooling = false,
        };
        var clock = new FakeTimeProvider(fixture.Clock.GetUtcNow());
        using var directory = new SqlUserDirectory(
            new SqlConnectionSource(Options.Create(new DatabaseOptions { ConnectionString = missing.ConnectionString })),
            clock,
            NullLogger<SqlUserDirectory>.Instance);

        DataUnavailableException failed = await Assert.ThrowsAsync<DataUnavailableException>(() => directory.SearchAsync("a", 20, Ct));
        Assert.IsType<SqlException>(failed.InnerException);

        // Within the retry delay no new scan starts: the answer is the recorded failure.
        DataUnavailableException early = await Assert.ThrowsAsync<DataUnavailableException>(() => directory.SearchAsync("a", 20, Ct));
        Assert.Same(failed, early.InnerException);

        clock.Advance(SqlUserDirectory.RetryDelay);
        DataUnavailableException retried = await Assert.ThrowsAsync<DataUnavailableException>(() => directory.SearchAsync("a", 20, Ct));
        Assert.IsType<SqlException>(retried.InnerException);
    }

    private async Task<Guid[]> SearchAsync(string query) =>
        (await Directory.SearchAsync(NameFolding.Fold(query), 50, Ct)).Select(u => u.Id).ToArray();
}
