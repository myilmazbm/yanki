using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Yanki.Data.Updates;
using Yanki.IntegrationTests.Data;
using Yanki.Server.Cli;
using Yanki.Server.Cli.Updates;

namespace Yanki.IntegrationTests.Updates;

/// <summary>
/// <c>yanki updates publish | withdraw | list</c> against real SQL, run as an operator runs them: what each refuses (and
/// that a refusal changes nothing), a run repeated after it succeeded, and two publishes at once.
/// </summary>
public sealed class UpdateCommandTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>, IDisposable
{
    private readonly UpdateKit _kit = new(fixture);

    public void Dispose() => _kit.Dispose();

    [RequiresSqlServerFact]
    public async Task Publish_refuses_a_sequence_that_is_not_the_highest_a_version_twice_and_a_package_the_envelope_does_not_describe()
    {
        await _kit.ResetAsync();
        string package = _kit.Package(5_000, out _);
        string first = await _kit.SignAsync(5, "1.0.0", package);
        Assert.Equal(ExitCode.Success, (await _kit.PublishAsync(first, package)).Code);

        // The same run again (say the operator lost the connection and does not know whether it committed): success, no change.
        (int code, string text) = await _kit.PublishAsync(first, package);
        Assert.Equal((ExitCode.Success, true), (code, text.Contains("already published by an earlier run", StringComparison.Ordinal)));

        // Sequence equal to or below the highest: refused, and the answer names the next sequence to sign with.
        string other = _kit.Package(5_000, out _);
        (code, text) = await _kit.PublishAsync(await _kit.SignAsync(5, "1.1.0", other), other);
        Assert.Equal((ExitCode.Failure, true), (code, text.Contains("--sequence 6", StringComparison.Ordinal)));
        (code, _) = await _kit.PublishAsync(await _kit.SignAsync(4, "1.1.0", other), other);
        Assert.Equal(ExitCode.Failure, code);

        // A version is published once, whatever the sequence.
        (code, text) = await _kit.PublishAsync(await _kit.SignAsync(6, "1.0.0", other), other);
        Assert.Equal((ExitCode.Failure, true), (code, text.Contains("1.0.0 was already published", StringComparison.Ordinal)));

        // The package must be the one the envelope describes; an envelope changed after signing is refused before SQL.
        (code, text) = await _kit.PublishAsync(await _kit.SignAsync(7, "1.2.0", package), other);
        Assert.Equal((ExitCode.Failure, true), (code, text.Contains("is not the package the envelope was signed for", StringComparison.Ordinal)));
        string changed = await _kit.SignAsync(8, "1.2.0", other);
        await File.WriteAllTextAsync(changed, (await File.ReadAllTextAsync(changed)).Replace(_kit.Key.KeyId, new string('0', 16), StringComparison.Ordinal));
        (code, text) = await _kit.PublishAsync(changed, other);
        Assert.Equal((ExitCode.Failure, true), (code, text.Contains("is not a usable envelope", StringComparison.Ordinal)));

        // A withdrawal's envelope (no offer) is not a release.
        (code, text) = await _kit.PublishAsync(await _kit.SignAsync(9, version: null, package: null), other);
        Assert.Equal((ExitCode.Failure, true), (code, text.Contains("yanki updates withdraw", StringComparison.Ordinal)));

        DesktopUpdateListing listing = await _kit.Store.ListAsync(CancellationToken.None);
        Assert.Equal(["1.0.0"], listing.Releases.Select(row => row.Version.ToString()));
        Assert.Equal(5, listing.Latest!.Sequence);
    }

    [RequiresSqlServerFact]
    public async Task Withdraw_checks_the_release_and_what_the_envelope_offers_instead_and_is_never_undone()
    {
        await _kit.ResetAsync();
        string package100 = await _kit.ReleaseAsync(1, "1.0.0");
        string package110 = await _kit.ReleaseAsync(2, "1.1.0");
        string publishedAt = _kit.Fixture.Clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        // The envelope offers the version being withdrawn.
        (int code, string text) = await _kit.WithdrawAsync("1.1.0", await _kit.SignAsync(3, "1.1.0", package110, publishedAt));
        Assert.Equal((ExitCode.Failure, true), (code, text.Contains("the version being withdrawn", StringComparison.Ordinal)));

        // The fallback described with another publication time: refused, and the answer gives the stored one to sign with.
        (code, text) = await _kit.WithdrawAsync("1.1.0", await _kit.SignAsync(3, "1.0.0", package100, "2020-01-01T00:00:00.000Z"));
        Assert.Equal((ExitCode.Failure, true), (code, text.Contains("--published-at " + publishedAt, StringComparison.Ordinal)));

        // Not a higher sequence; a version never published.
        Assert.Equal(ExitCode.Failure, (await _kit.WithdrawAsync("1.1.0", await _kit.SignAsync(2, "1.0.0", package100, publishedAt))).Code);
        Assert.Equal(ExitCode.Failure, (await _kit.WithdrawAsync("9.9.9", await _kit.SignAsync(3, "1.0.0", package100, publishedAt))).Code);

        // The withdrawal, then the same run again.
        string withdrawal = await _kit.SignAsync(3, "1.0.0", package100, publishedAt);
        Assert.Equal(ExitCode.Success, (await _kit.WithdrawAsync("1.1.0", withdrawal)).Code);
        Assert.Equal(ExitCode.Success, (await _kit.WithdrawAsync("1.1.0", withdrawal)).Code);

        // Nothing brings 1.1.0 back: not as a fallback of another withdrawal, not as a new publish of the same version.
        (code, text) = await _kit.WithdrawAsync("1.0.0", await _kit.SignAsync(4, "1.1.0", package110, publishedAt));
        Assert.Equal((ExitCode.Failure, true), (code, text.Contains("never offered again", StringComparison.Ordinal)));
        (code, _) = await _kit.PublishAsync(await _kit.SignAsync(4, "1.1.0", package110), package110);
        Assert.Equal(ExitCode.Failure, code);

        DesktopUpdateListing listing = await _kit.Store.ListAsync(CancellationToken.None);
        Assert.Equal((3L, "1.0.0"), (listing.Latest!.Sequence, listing.Latest.Version));
        Assert.Equal([("1.1.0", true), ("1.0.0", false)], listing.Releases.Select(row => (row.Version.ToString(), row.WithdrawnAt is not null)));
        Assert.Contains("Next sequence: 4", UpdatesCommand.Render(listing, _kit.Node.Options), StringComparison.Ordinal);
    }

    [RequiresSqlServerFact]
    public async Task Withdrawing_an_older_release_keeps_offering_the_current_one_and_a_rerun_publish_says_what_is_served()
    {
        await _kit.ResetAsync();
        await _kit.ReleaseAsync(1, "1.0.0");
        string package110 = await _kit.ReleaseAsync(2, "1.1.0");
        string package120 = _kit.Package(1_000, out _);
        string envelope120 = await _kit.SignAsync(3, "1.2.0", package120);
        Assert.Equal(ExitCode.Success, (await _kit.PublishAsync(envelope120, package120)).Code);
        string publishedAt = _kit.Fixture.Clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        // 1.2.0 is offered; withdrawing 1.0.0 with an envelope that offers nothing, or the lower 1.1.0, would stop its rollout.
        (int code, string text) = await _kit.WithdrawAsync("1.0.0", await _kit.SignAsync(4, version: null, package: null));
        Assert.Equal((ExitCode.Failure, true), (code, text.Contains("Sign the withdrawal offering 1.2.0: --version 1.2.0", StringComparison.Ordinal)));
        (code, _) = await _kit.WithdrawAsync("1.0.0", await _kit.SignAsync(4, "1.1.0", package110, publishedAt));
        Assert.Equal(ExitCode.Failure, code);
        Assert.Equal(ExitCode.Success, (await _kit.WithdrawAsync("1.0.0", await _kit.SignAsync(4, "1.2.0", package120, publishedAt))).Code);

        // Then 1.2.0 itself is withdrawn; rerunning its old publish succeeds as before but says it is not what is served.
        Assert.Equal(ExitCode.Success, (await _kit.WithdrawAsync("1.2.0", await _kit.SignAsync(5, "1.1.0", package110, publishedAt))).Code);
        (code, text) = await _kit.PublishAsync(envelope120, package120);
        Assert.Equal(ExitCode.Success, code);
        Assert.Contains("1.2.0 was withdrawn at", text, StringComparison.Ordinal);
        Assert.Contains("desktops are served sequence 5", text, StringComparison.Ordinal);

        DesktopUpdateListing listing = await _kit.Store.ListAsync(CancellationToken.None);
        Assert.Equal((5L, "1.1.0"), (listing.Latest!.Sequence, listing.Latest.Version));
    }

    [RequiresSqlServerFact]
    public async Task Publish_and_withdraw_refuse_a_key_the_node_does_not_trust_and_every_key_while_the_list_is_empty()
    {
        await _kit.ResetAsync();
        await _kit.ReleaseAsync(1, "1.0.0");
        using var other = new InMemoryUpdateKey();

        // Signed by a key the node does not list: refused before anything is stored, naming the setting and the key.
        string package110 = _kit.Package(1_000, out _);
        string untrusted = await _kit.SignAsync(2, "1.1.0", package110, key: other);
        (int code, string text) = await _kit.PublishAsync(untrusted, package110);
        Assert.Equal(ExitCode.Failure, code);
        Assert.Contains($"signed by key {other.KeyId}, which is not in Yanki:Updates:TrustedKeyIds", text, StringComparison.Ordinal);
        (code, text) = await _kit.WithdrawAsync("1.0.0", await _kit.SignAsync(2, version: null, package: null, key: other));
        Assert.Equal((ExitCode.Failure, true), (code, text.Contains(other.KeyId, StringComparison.Ordinal)));

        // An empty list refuses even the right key, and says the list must be set first.
        var unset = new UpdatesCommand.UpdateNode(new UpdatesOptions(), UpdateKit.ActorName);
        string trusted = await _kit.SignAsync(2, "1.1.0", package110);
        (code, text) = await _kit.PublishAsync(trusted, package110, unset);
        Assert.Equal((ExitCode.Failure, true), (code, text.Contains("Yanki:Updates:TrustedKeyIds is not set on this node", StringComparison.Ordinal)));
        (code, text) = await _kit.WithdrawAsync("1.0.0", await _kit.SignAsync(2, version: null, package: null), unset);
        Assert.Equal((ExitCode.Failure, true), (code, text.Contains("is not set on this node", StringComparison.Ordinal)));

        // Nothing was stored and no version was spent: 1.1.0 with sequence 2 still publishes with the trusted key.
        DesktopUpdateListing listing = await _kit.Store.ListAsync(CancellationToken.None);
        Assert.Equal((1L, 1), (listing.Latest!.Sequence, listing.Releases.Count));
        Assert.Equal(1, await AuditCountAsync());
        Assert.Equal(ExitCode.Success, (await _kit.PublishAsync(trusted, package110)).Code);

        // list says whether the served key is in the list; the setting refuses an id not in the protocol's form.
        listing = await _kit.Store.ListAsync(CancellationToken.None);
        Assert.Contains($"key {_kit.Key.KeyId}, in Yanki:Updates:TrustedKeyIds", UpdatesCommand.Render(listing, _kit.Node.Options), StringComparison.Ordinal);
        Assert.Contains($"key {_kit.Key.KeyId}, NOT in Yanki:Updates:TrustedKeyIds", UpdatesCommand.Render(listing, unset.Options), StringComparison.Ordinal);
        Assert.True(new ValidateUpdatesOptions().Validate(null, new UpdatesOptions { TrustedKeyIds = [_kit.Key.KeyId.ToUpperInvariant()] }).Failed);
    }

    [RequiresSqlServerFact]
    public async Task Publish_and_withdraw_each_write_one_audit_row_in_their_transaction_and_a_rerun_writes_none()
    {
        await _kit.ResetAsync();
        string package100 = await _kit.ReleaseAsync(1, "1.0.0");
        string package110 = _kit.Package(1_000, out _);
        string envelope110 = await _kit.SignAsync(2, "1.1.0", package110);
        Assert.Equal(ExitCode.Success, (await _kit.PublishAsync(envelope110, package110)).Code);
        Assert.Equal(ExitCode.Success, (await _kit.PublishAsync(envelope110, package110)).Code);
        string publishedAt = _kit.Fixture.Clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        string back = await _kit.SignAsync(3, "1.0.0", package100, publishedAt);
        Assert.Equal(ExitCode.Success, (await _kit.WithdrawAsync("1.1.0", back)).Code);
        Assert.Equal(ExitCode.Success, (await _kit.WithdrawAsync("1.1.0", back)).Code);
        Assert.Equal(ExitCode.Success, (await _kit.WithdrawAsync("1.0.0", await _kit.SignAsync(4, version: null, package: null))).Code);

        var rows = new List<(string Action, string Target, string Data)>();
        await using (SqlConnection connection = await _kit.Fixture.OpenAsync(CancellationToken.None))
        {
            await using var command = new SqlCommand(
                """
                SELECT action, actor_id, actor_name, target_type, target_id, ip_address, data
                FROM dbo.audit_logs WHERE action LIKE N'desktop[_]update.%';
                """,
                connection);
            await using SqlDataReader reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                Assert.True(await reader.IsDBNullAsync(1));
                Assert.Equal((UpdateKit.ActorName, "desktop_release"), (reader.GetString(2), reader.GetString(3)));
                Assert.True(await reader.IsDBNullAsync(5));
                rows.Add((reader.GetString(0), reader.GetString(4), reader.GetString(6)));
            }
        }

        // One row per change (the reruns wrote none), each with the version, the sequence and the key id.
        string key = _kit.Key.KeyId;
        Assert.Equal(
            [
                ("desktop_update.publish", "1.0.0", $$"""{"version":"1.0.0","sequence":1,"keyId":"{{key}}"}"""),
                ("desktop_update.publish", "1.1.0", $$"""{"version":"1.1.0","sequence":2,"keyId":"{{key}}"}"""),
                ("desktop_update.withdraw", "1.1.0", $$"""{"version":"1.1.0","sequence":3,"keyId":"{{key}}","offers":"1.0.0"}"""),
                ("desktop_update.withdraw", "1.0.0", $$"""{"version":"1.0.0","sequence":4,"keyId":"{{key}}","offers":null}"""),
            ],
            rows.OrderBy(row => JsonDocument.Parse(row.Data).RootElement.GetProperty("sequence").GetInt64()));
    }

    private Task<int> AuditCountAsync() =>
        _kit.Fixture.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.audit_logs WHERE action LIKE N'desktop[_]update.%'", CancellationToken.None);

    [RequiresSqlServerFact]
    public async Task The_commands_are_on_the_command_line_and_need_no_running_node()
    {
        await _kit.ResetAsync();
        string connection = "Yanki:Database:ConnectionString=" + _kit.Fixture.ConnectionString;
        Assert.Equal(ExitCode.Success, await YankiCommandLine.RunAsync(["updates", "list", "--set", connection], CancellationToken.None));
        Assert.Equal(ExitCode.Failure, await YankiCommandLine.RunAsync(["updates", "withdraw", "1.0.0", "--envelope", _kit.NextPath(".json"), "--set", connection], CancellationToken.None));
    }

    [RequiresSqlServerFact]
    public async Task Publishes_at_once_leave_every_release_with_its_envelope_and_the_highest_sequence_served()
    {
        await _kit.ResetAsync();

        // Two operators (or two nodes) at once: two envelopes with sequence 10 and six more with 11 to 16, in parallel.
        var runs = new List<(long Sequence, string Version, string Envelope, string Package)>();
        for (int i = 0; i < 8; i++)
        {
            long sequence = i == 0 ? 10 : 9 + i;
            string version = $"2.0.{i}";
            string package = _kit.Package(20_000, out _);
            runs.Add((sequence, version, await _kit.SignAsync(sequence, version, package), package));
        }

        (int Code, string Text)[] results = await Task.WhenAll(runs.Select(run => Task.Run(() => _kit.PublishAsync(run.Envelope, run.Package))));

        long[] published = [.. runs.Where((_, i) => results[i].Code == ExitCode.Success).Select(run => run.Sequence)];
        Assert.True(published.Count(sequence => sequence == 10) <= 1);
        Assert.All(results.Where(result => result.Code != ExitCode.Success), result => Assert.Contains("is not greater than the highest stored sequence", result.Text, StringComparison.Ordinal));

        // No release without its envelope (a refused run left nothing), and the route serves the highest one.
        DesktopUpdateListing listing = await _kit.Store.ListAsync(CancellationToken.None);
        Assert.Equal(published.Length, listing.Releases.Count);
        Assert.Equal(published.Length, await _kit.Fixture.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.desktop_update_envelopes", CancellationToken.None));
        Assert.Equal(published.Max(), listing.Latest!.Sequence);
        Assert.Equal(16, listing.Latest.Sequence);
    }
}
