using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Yanki.Data;
using Yanki.Data.Updates;
using Yanki.IntegrationTests.Data;
using Yanki.Server.Cli;
using Yanki.Server.Cli.Updates;

namespace Yanki.IntegrationTests.Updates;

/// <summary>
/// What the update tests share: a folder for package and envelope files (deleted afterwards), the commands run as an
/// operator runs them (their exit code and their text), and the store over the fixture's database.
/// </summary>
internal sealed class UpdateKit : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "yanki-updates-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)));
    private int _files;

    public UpdateKit(YankiDatabaseFixture fixture)
    {
        Fixture = fixture;
        Directory.CreateDirectory(_folder);
        Store = new SqlDesktopUpdateStore(fixture.Resolve<SqlConnectionSource>(), fixture.Clock);
    }

    public YankiDatabaseFixture Fixture { get; }

    public SqlDesktopUpdateStore Store { get; }

    public InMemoryUpdateKey Key { get; } = new();

    /// <summary>The account name the commands record as the audit row's actor in these tests.</summary>
    public const string ActorName = @"EXAMPLE\yanki-update-operator";

    /// <summary>The node the commands run on: it trusts <see cref="Key"/> only.</summary>
    public UpdatesCommand.UpdateNode Node => new(new UpdatesOptions { TrustedKeyIds = [Key.KeyId] }, ActorName);

    /// <summary>Empties both update tables and the update audit rows of the fixture's database (the tests of one class share it).</summary>
    public async Task ResetAsync()
    {
        await using SqlConnection connection = await Fixture.OpenAsync(CancellationToken.None);
        await using var command = new SqlCommand(
            "DELETE dbo.desktop_update_envelopes; DELETE dbo.desktop_releases; DELETE dbo.audit_logs WHERE action LIKE N'desktop[_]update.%';",
            connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Writes random bytes as a package file.</summary>
    public string Package(int size, out byte[] bytes)
    {
        bytes = RandomNumberGenerator.GetBytes(size);
        string path = NextPath(".bin");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary><c>yanki updates sign</c> with <paramref name="key"/> (default <see cref="Key"/>); the envelope file's path.</summary>
    public async Task<string> SignAsync(
        long sequence,
        string? version,
        string? package,
        string? publishedAt = null,
        InMemoryUpdateKey? key = null)
    {
        string output = NextPath(".json");
        var error = new StringWriter();
        int code = await UpdatesCommand.SignAsync(
            new UpdatesCommand.SignRequest(sequence.ToString(System.Globalization.CultureInfo.InvariantCulture), version, package, publishedAt, version is null, output),
            () => (key ?? Key).Borrow(),
            Fixture.Clock,
            TextWriter.Null,
            error,
            CancellationToken.None);
        Assert.True(code == ExitCode.Success, error.ToString());
        return output;
    }

    public async Task<(int Code, string Text)> PublishAsync(string envelope, string package, UpdatesCommand.UpdateNode? node = null)
    {
        var text = new StringWriter();
        int code = await UpdatesCommand.PublishAsync(Store, node ?? Node, envelope, package, text, text, CancellationToken.None);
        return (code, text.ToString());
    }

    public async Task<(int Code, string Text)> WithdrawAsync(string version, string envelope, UpdatesCommand.UpdateNode? node = null)
    {
        var text = new StringWriter();
        int code = await UpdatesCommand.WithdrawAsync(Store, node ?? Node, version, envelope, text, text, CancellationToken.None);
        return (code, text.ToString());
    }

    /// <summary>Signs and publishes a release with a package of <paramref name="size"/> random bytes; the package file.</summary>
    public async Task<string> ReleaseAsync(long sequence, string version, int size = 1_000)
    {
        string package = Package(size, out _);
        (int code, string text) = await PublishAsync(await SignAsync(sequence, version, package), package);
        Assert.True(code == ExitCode.Success, text);
        return package;
    }

    /// <summary>The route's JSON for an envelope file (what the node serves after storing it).</summary>
    public static string RouteJson(string envelopeFile)
    {
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(envelopeFile));
        System.Text.Json.JsonElement root = document.RootElement;
        return $$"""{"format":1,"keyId":"{{root.GetProperty("keyId").GetString()}}","manifest":"{{root.GetProperty("manifest").GetString()}}","signature":"{{root.GetProperty("signature").GetString()}}"}""";
    }

    public string NextPath(string extension) => Path.Combine(_folder, $"{Interlocked.Increment(ref _files)}{extension}");

    public void Dispose()
    {
        Key.Dispose();
        Store.Dispose();
        Directory.Delete(_folder, recursive: true);
    }
}
