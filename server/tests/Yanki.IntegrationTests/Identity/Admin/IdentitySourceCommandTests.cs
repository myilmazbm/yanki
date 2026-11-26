using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Identity.Sessions;
using Yanki.Server.Cli;
using Yanki.Server.Hosting;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Identity.Admin;

/// <summary>
/// <c>yanki identity-source add</c>: the first identity source without SQL. The command must store the
/// row the admin API stores for the same document (the same handler, the same key ring), refuse what the
/// API refuses without writing anything, and, like <c>admin grant</c>, run only for a local
/// administrator and leave one audit row marked as coming from the command line.
/// </summary>
public sealed class IdentitySourceCommandTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private const string Secret = "Boot-bind-Secret-0123";
    private const string BaseDn = "DC=corp,DC=example";
    private const string KeyRing = "Yanki:Identity:KeyRing:ProtectionDescriptor=LOCAL=user";

    static IdentitySourceCommandTests() => YankiTestEnvironment.Ensure();

    [Fact]
    public async Task The_command_is_registered_on_the_command_line()
    {
        Assert.Equal(ExitCode.Success, await YankiCommandLine.RunAsync(["identity-source", "add", "--help"], CancellationToken.None));
        Assert.NotEqual(ExitCode.Success, await YankiCommandLine.RunAsync(["identity-source", "add"], CancellationToken.None));
    }

    [RequiresSqlServerFact]
    public async Task The_command_stores_the_row_the_admin_api_stores_for_the_same_document()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        await using SessionNodeHost node = await SessionNodeHost.StartAsync(
            fixture.ConnectionString, [KeyRing, "Yanki:Identity:Directory:SyncEnabled=false"]);
        using HttpClient http = node.Server.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await AdminTokenAsync(node, cts.Token));
        string name = "boot-" + Guid.NewGuid().ToString("N");
        string document = Document(name, withSecret: true);

        // Through the API, then deleted, so the identical document (same name) can go through the command.
        using HttpResponseMessage created = await http.PostAsync(
            new Uri("/api/v1/admin/identity-sources", UriKind.Relative), new StringContent(document, Encoding.UTF8, "application/json"), cts.Token);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Guid apiId = JsonDocument.Parse(await created.Content.ReadAsStringAsync(cts.Token)).RootElement.GetProperty("id").GetGuid();
        StoredRow api = (await StoredAsync(name, cts.Token))!;
        using HttpResponseMessage deleted = await http.DeleteAsync(new Uri($"/api/v1/admin/identity-sources/{apiId:D}", UriKind.Relative), cts.Token);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        string path = await WriteTempAsync(document, cts.Token);
        try
        {
            Assert.Equal(ExitCode.Success, await RunAsync(path, cts.Token));
        }
        finally
        {
            File.Delete(path);
        }

        StoredRow cli = (await StoredAsync(name, cts.Token))!;
        Assert.Equal((api.Kind, api.HomeDomain, api.Enabled), (cli.Kind, cli.HomeDomain, cli.Enabled));

        // The protected blob is randomized; everything else of the stored config is identical, and the
        // node (another host, the same key ring) reads the command's blob back to the secret.
        Assert.Equal(WithoutBlob(api.Config), WithoutBlob(cli.Config));
        Assert.DoesNotContain(Secret, cli.Config, StringComparison.Ordinal);
        string blob = JsonNode.Parse(cli.Config)!["bindPasswordProtected"]!.GetValue<string>();
        Assert.StartsWith("dp1:", blob, StringComparison.Ordinal);
        Assert.Equal(Secret, await node.Resolve<ISecretProtector>().UnprotectAsync(blob, cts.Token));

        // One audit row, the API's action, no actor user, marked as the command line, no secret.
        string? audit = await fixture.ScalarAsync<string>(
            "SELECT data FROM audit_logs WHERE action = 'identity_source.create' AND target_id = @id AND actor_id IS NULL;",
            cts.Token,
            new SqlParameter("@id", cli.Id.ToString("D")));
        Assert.NotNull(audit);
        Assert.Contains("\"via\":\"cli\"", audit, StringComparison.Ordinal);
        Assert.Contains("\"operatorSid\":", audit, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, audit, StringComparison.Ordinal);
        Assert.DoesNotContain("Protected", audit, StringComparison.Ordinal);
        Assert.Equal(1, await AuditCountAsync(cli.Id, cts.Token));
    }

    [RequiresSqlServerFact]
    public async Task A_document_the_api_refuses_changes_nothing()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        string existing = "boot-" + Guid.NewGuid().ToString("N");
        Assert.Equal(ExitCode.Success, (await RunStdinAsync(Document(existing, withSecret: false), cts.Token)).Exit);

        string fresh = "boot-" + Guid.NewGuid().ToString("N");
        string[] refused =
        [
            Document(existing, withSecret: false),                                  // duplicate name
            Document(fresh, withSecret: false).Replace("\"upnSuffixes\"", "\"unknownField\"", StringComparison.Ordinal),
            Document(fresh, withSecret: false).Replace("\"active-directory\"", "1", StringComparison.Ordinal),
            Document(" " + fresh, withSecret: false),                               // padded name
            "{\"kind\":\"active-directory\",\"name\":\"" + fresh + "\" " + Secret,  // not JSON, with a secret in it
            "null",
        ];

        int sources = await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM identity_sources;", cts.Token);
        int audits = await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM audit_logs;", cts.Token);
        foreach (string document in refused)
        {
            (int exit, string printed) = await RunStdinAsync(document, cts.Token);
            Assert.Equal(ExitCode.Failure, exit);

            // What the command prints on a refusal (stdout and stderr): the errors, never the document.
            Assert.NotEmpty(printed);
            Assert.DoesNotContain(Secret, printed, StringComparison.Ordinal);
            Assert.DoesNotContain(existing, printed, StringComparison.Ordinal);
            Assert.DoesNotContain(fresh, printed, StringComparison.Ordinal);
            Assert.DoesNotContain(BaseDn, printed, StringComparison.Ordinal);
        }

        Assert.Equal(sources, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM identity_sources;", cts.Token));
        Assert.Equal(audits, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM audit_logs;", cts.Token));
    }

    [RequiresSqlServerFact]
    public async Task Standard_input_is_read_as_utf8_whatever_the_console_code_page()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        const string adminGroupDn = "CN=Yankı Yöneticileri,OU=Kullanıcılar,DC=corp,DC=example";
        string name = "boot-" + Guid.NewGuid().ToString("N");
        string document = Document(name, withSecret: false).Replace(
            "\"upnSuffixes\"", "\"adminGroupDn\":\"" + adminGroupDn + "\",\"upnSuffixes\"", StringComparison.Ordinal);

        Assert.Equal(ExitCode.Success, (await RunStdinAsync(document, cts.Token)).Exit);

        StoredRow stored = (await StoredAsync(name, cts.Token))!;
        Assert.Equal(adminGroupDn, JsonNode.Parse(stored.Config)!["adminGroupDn"]!.GetValue<string>());
    }

    [RequiresSqlServerFact]
    public async Task A_caller_who_is_not_a_local_administrator_changes_nothing()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        string name = "boot-" + Guid.NewGuid().ToString("N");

        int exit = await IdentitySourceCommand.RunAsync(
            Arguments(),
            "-",
            isLocalAdministrator: () => false,
            () => new MemoryStream(Encoding.UTF8.GetBytes(Document(name, withSecret: false))),
            TextWriter.Null,
            TextWriter.Null,
            cts.Token);

        Assert.Equal(ExitCode.Failure, exit);
        Assert.Null(await StoredAsync(name, cts.Token));
    }

    private static string Document(string name, bool withSecret)
    {
        string suffix = "t" + Guid.NewGuid().ToString("N")[..8] + ".example";
        string secret = withSecret ? ",\"bindUser\":\"svc-yanki@corp.example\",\"bindPassword\":\"" + Secret + "\"" : string.Empty;
        return "{\"kind\":\"active-directory\",\"name\":\"" + name + "\",\"homeDomain\":\"yanki.test\",\"enabled\":true," +
            "\"config\":{\"domain\":\"corp.example\",\"servers\":[\"dc1.corp.example\"],\"baseDn\":\"" + BaseDn + "\"," +
            "\"upnSuffixes\":[\"" + suffix + "\"]" + secret + "}}";
    }

    private Task<int> RunAsync(string path, CancellationToken ct) =>
        IdentitySourceCommand.RunAsync(
            Arguments(), path, isLocalAdministrator: () => true, () => Stream.Null, TextWriter.Null, TextWriter.Null, ct);

    /// <summary>Pipes the document's UTF-8 bytes to the command, as a shell does; returns everything it printed.</summary>
    private async Task<(int Exit, string Printed)> RunStdinAsync(string document, CancellationToken ct)
    {
        using var printed = new StringWriter();
        int exit = await IdentitySourceCommand.RunAsync(
            Arguments(),
            "-",
            isLocalAdministrator: () => true,
            () => new MemoryStream(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(document)),
            printed,
            printed,
            ct);
        return (exit, printed.ToString());
    }

    private HostStartupArguments Arguments() => new(
        ConfigFile: null,
        Roles: null,
        Urls: [],
        Settings:
        [
            $"Yanki:Database:ConnectionString={fixture.ConnectionString}",
            "Yanki:Database:MigrateOnStartup=false",
            KeyRing,
        ],
        HostSettings: ["--environment", "Production"])
    {
        DataDirectory = Path.Combine(Path.GetTempPath(), "yanki-tests", "data-" + Guid.NewGuid().ToString("N")),
    };

    private static async Task<string> WriteTempAsync(string document, CancellationToken ct)
    {
        string path = Path.Combine(Path.GetTempPath(), "yanki-tests", "source-" + Guid.NewGuid().ToString("N") + ".json");
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, document, ct);
        return path;
    }

    private async Task<string> AdminTokenAsync(SessionNodeHost node, CancellationToken ct)
    {
        Guid id = (await fixture.CreateUsersAsync(1, "boot-admin-" + Guid.NewGuid().ToString("N")[..8] + "-", ct))[0];
        await using (SqlConnection connection = await fixture.OpenAsync(ct))
        await using (var command = new SqlCommand("UPDATE users SET is_org_admin = 1 WHERE id = @id;", connection))
        {
            command.Parameters.AddWithValue("@id", id);
            await command.ExecuteNonQueryAsync(ct);
        }

        IssuedSession session = await node.Resolve<ISessionIssuer>()
            .IssueAsync(new SessionIssueRequest(id, SessionAuthMethod.LdapBind, null, null, null), ct);
        return session.Token;
    }

    private async Task<StoredRow?> StoredAsync(string name, CancellationToken ct)
    {
        await using SqlConnection connection = await fixture.OpenAsync(ct);
        await using var command = new SqlCommand("SELECT id, kind, home_domain, enabled, config FROM identity_sources WHERE name = @name;", connection);
        command.Parameters.AddWithValue("@name", name);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new StoredRow(reader.GetGuid(0), reader.GetByte(1), reader.GetString(2), reader.GetBoolean(3), reader.GetString(4))
            : null;
    }

    private Task<int> AuditCountAsync(Guid id, CancellationToken ct) =>
        fixture.ScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE target_id = @id;", ct, new SqlParameter("@id", id.ToString("D")));

    private static string WithoutBlob(string config)
    {
        JsonObject root = JsonNode.Parse(config)!.AsObject();
        Assert.True(root.Remove("bindPasswordProtected"));
        return root.ToJsonString();
    }

    private sealed record StoredRow(Guid Id, byte Kind, string HomeDomain, bool Enabled, string Config);
}
