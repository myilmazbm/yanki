using System.Net;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.Admin;

/// <summary>
/// Identity source CRUD through the admin API: the config goes through the kind's handler, a secret
/// can be written and never read back, and every write leaves exactly one audit row (ids, no names).
/// </summary>
public sealed class IdentitySourceAdminTests(AdminHostFixture host) : IClassFixture<AdminHostFixture>
{
    private const string Secret = "S3cret-bind-password";

    private static CancellationToken Ct => CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task A_secret_is_stored_protected_kept_on_update_and_never_returned()
    {
        (HttpClient client, Guid admin) = await host.AdminAsync(Ct);
        using (client)
        {
            string name = Unique("corp");
            using HttpResponseMessage created = await SendAsync(client, "POST", "/api/v1/admin/identity-sources",
                $$$"""{"kind":"active-directory","name":"{{{name}}}","homeDomain":"corp.example","enabled":true,"config":{"server":"dc1.corp.example","bindPassword":"{{{Secret}}}"}}""");
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            string createdBody = await created.Content.ReadAsStringAsync(Ct);
            AssertNoSecret(createdBody);

            using JsonDocument createdJson = JsonDocument.Parse(createdBody);
            Guid id = createdJson.RootElement.GetProperty("id").GetGuid();
            Assert.Equal($"/api/v1/admin/identity-sources/{id:D}", created.Headers.Location?.OriginalString);
            Assert.Equal("active-directory", createdJson.RootElement.GetProperty("kind").GetString());
            Assert.True(createdJson.RootElement.GetProperty("config").GetProperty("bindPasswordSet").GetBoolean());

            string stored = (await StoredConfigAsync(id))!;
            Assert.DoesNotContain(Secret, stored, StringComparison.Ordinal);
            Assert.Contains(FakeConfigHandler.ProtectedPrefix, stored, StringComparison.Ordinal);

            // Update without resending the secret: the handler carries it over.
            using HttpResponseMessage updated = await SendAsync(client, "PUT", $"/api/v1/admin/identity-sources/{id:D}",
                $$$"""{"name":"{{{name}}}","enabled":false,"config":{"server":"dc2.corp.example","bindPasswordSet":true}}""");
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            AssertNoSecret(await updated.Content.ReadAsStringAsync(Ct));
            Assert.Equal(stored.Replace("dc1", "dc2", StringComparison.Ordinal), await StoredConfigAsync(id));

            string list = await client.GetStringAsync(new Uri("/api/v1/admin/identity-sources", UriKind.Relative), Ct);
            string single = await client.GetStringAsync(new Uri($"/api/v1/admin/identity-sources/{id:D}", UriKind.Relative), Ct);
            AssertNoSecret(list);
            AssertNoSecret(single);
            using JsonDocument singleJson = JsonDocument.Parse(single);
            Assert.False(singleJson.RootElement.GetProperty("enabled").GetBoolean());
            Assert.Equal("dc2.corp.example", singleJson.RootElement.GetProperty("config").GetProperty("server").GetString());

            IReadOnlyList<AuditRow> audit = await host.AuditByAsync(admin, Ct);
            Assert.Equal(["identity_source.create", "identity_source.update"], audit.Select(row => row.Action));
            Assert.All(audit, row =>
            {
                Assert.Equal("identity_source", row.TargetType);
                Assert.Equal(id.ToString("D"), row.TargetId);
                Assert.Null(row.ActorName);
                AssertNoSecret(row.Data ?? string.Empty);
            });
            Assert.Contains("\"configChanged\":true", audit[1].Data, StringComparison.Ordinal);
        }
    }

    [RequiresSqlServerFact]
    public async Task Invalid_input_is_refused_with_400_and_writes_nothing()
    {
        (HttpClient client, Guid admin) = await host.AdminAsync(Ct);
        using (client)
        {
            string[] bodies =
            [
                // The handler refuses the config.
                $$$"""{"kind":"active-directory","name":"{{{Unique("bad")}}}","homeDomain":"corp.example","enabled":true,"config":{}}""",

                // No handler for this kind.
                $$$"""{"kind":"saml","name":"{{{Unique("bad")}}}","homeDomain":"corp.example","enabled":true,"config":{"server":"x"}}""",

                // Name with surrounding white space, missing home domain, config not an object.
                """{"kind":"active-directory","name":" padded ","homeDomain":"corp.example","enabled":true,"config":{"server":"x"}}""",
                $$$"""{"kind":"active-directory","name":"{{{Unique("bad")}}}","enabled":true,"config":{"server":"x"}}""",
                $$$"""{"kind":"active-directory","name":"{{{Unique("bad")}}}","homeDomain":"corp.example","enabled":true,"config":"x"}""",

                // Kinds are names, not numbers.
                $$$"""{"kind":1,"name":"{{{Unique("bad")}}}","homeDomain":"corp.example","enabled":true,"config":{"server":"x"}}""",
            ];

            foreach (string body in bodies)
            {
                using HttpResponseMessage response = await SendAsync(client, "POST", "/api/v1/admin/identity-sources", body);
                Assert.True(
                    response.StatusCode == HttpStatusCode.BadRequest,
                    $"{body} -> {response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
            }

            Assert.Empty(await host.AuditByAsync(admin, Ct));
        }
    }

    [RequiresSqlServerFact]
    public async Task Duplicate_names_conflict_and_delete_is_audited()
    {
        (HttpClient client, Guid admin) = await host.AdminAsync(Ct);
        using (client)
        {
            string name = Unique("dup");
            string body = $$$"""{"kind":"active-directory","name":"{{{name}}}","homeDomain":"corp.example","enabled":true,"config":{"server":"x"}}""";
            using HttpResponseMessage first = await SendAsync(client, "POST", "/api/v1/admin/identity-sources", body);
            using HttpResponseMessage second = await SendAsync(client, "POST", "/api/v1/admin/identity-sources", body);
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);

            Guid id = JsonDocument.Parse(await first.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("id").GetGuid();
            using HttpResponseMessage deleted = await SendAsync(client, "DELETE", $"/api/v1/admin/identity-sources/{id:D}", null);
            using HttpResponseMessage again = await SendAsync(client, "DELETE", $"/api/v1/admin/identity-sources/{id:D}", null);
            using HttpResponseMessage gone = await SendAsync(client, "GET", $"/api/v1/admin/identity-sources/{id:D}", null);
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);

            Assert.Equal(["identity_source.create", "identity_source.delete"], (await host.AuditByAsync(admin, Ct)).Select(row => row.Action));
        }
    }

    [RequiresSqlServerFact]
    public async Task A_source_with_users_cannot_be_deleted()
    {
        (HttpClient client, Guid admin) = await host.AdminAsync(Ct);
        using (client)
        {
            // The fixture's seeded source owns every test user, the admin included.
            using HttpResponseMessage response = await SendAsync(
                client, "DELETE", $"/api/v1/admin/identity-sources/{host.Database.IdentitySourceId:D}", null);

            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Empty(await host.AuditByAsync(admin, Ct));
            Assert.Equal(1, await host.Database.ScalarAsync<int>(
                "SELECT COUNT(*) FROM identity_sources WHERE id = @id;", Ct, new SqlParameter("@id", host.Database.IdentitySourceId)));
        }
    }

    [RequiresSqlServerFact]
    public async Task A_source_of_a_kind_without_a_handler_is_listed_without_its_config()
    {
        (HttpClient client, _) = await host.AdminAsync(Ct);
        using (client)
        {
            // SAML has no configuration handler in M1 (Active Directory and OIDC have real ones since the
            // directory and OIDC areas were merged), so nothing can tell which of its fields are secret.
            Guid id = Guid.NewGuid();
            await host.ExecuteAsync(
                """
                INSERT INTO identity_sources (id, kind, name, home_domain, config, enabled, created_at, updated_at)
                VALUES (@id, 4, @name, 'corp.example', '{"signingSecret":"raw-saml-secret"}', 1, SYSUTCDATETIME(), SYSUTCDATETIME());
                """,
                Ct,
                new SqlParameter("@id", id),
                new SqlParameter("@name", Unique("saml")));

            string single = await client.GetStringAsync(new Uri($"/api/v1/admin/identity-sources/{id:D}", UriKind.Relative), Ct);
            string list = await client.GetStringAsync(new Uri("/api/v1/admin/identity-sources", UriKind.Relative), Ct);

            Assert.DoesNotContain("raw-saml-secret", single, StringComparison.Ordinal);
            Assert.DoesNotContain("raw-saml-secret", list, StringComparison.Ordinal);
            Assert.Equal("saml", JsonDocument.Parse(single).RootElement.GetProperty("kind").GetString());
            Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(single).RootElement.GetProperty("config").ValueKind);

            using HttpResponseMessage update = await SendAsync(client, "PUT", $"/api/v1/admin/identity-sources/{id:D}",
                """{"name":"renamed","enabled":true,"config":{}}""");
            Assert.Equal(HttpStatusCode.BadRequest, update.StatusCode);
        }
    }

    [RequiresSqlServerFact]
    public async Task An_update_that_lost_a_race_conflicts_instead_of_overwriting()
    {
        (HttpClient client, Guid admin) = await host.AdminAsync(Ct);
        using (client)
        {
            string name = Unique("race");
            using HttpResponseMessage created = await SendAsync(client, "POST", "/api/v1/admin/identity-sources",
                $$$"""{"kind":"active-directory","name":"{{{name}}}","homeDomain":"corp.example","enabled":true,"config":{"server":"x"}}""");
            Guid id = JsonDocument.Parse(await created.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("id").GetGuid();

            // Another node changes the row while this request's handler prepares the config.
            host.ConfigHandler.OnPrepare = () => host.ExecuteAsync(
                "UPDATE identity_sources SET config = '{\"server\":\"other\"}' WHERE id = @id;", Ct, new SqlParameter("@id", id));
            try
            {
                using HttpResponseMessage update = await SendAsync(client, "PUT", $"/api/v1/admin/identity-sources/{id:D}",
                    $$$"""{"name":"{{{name}}}","enabled":true,"config":{"server":"mine"}}""");
                Assert.Equal(HttpStatusCode.Conflict, update.StatusCode);
            }
            finally
            {
                host.ConfigHandler.OnPrepare = null;
            }

            Assert.Equal("{\"server\":\"other\"}", await StoredConfigAsync(id));
            Assert.Equal(["identity_source.create"], (await host.AuditByAsync(admin, Ct)).Select(row => row.Action));
        }
    }

    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    private static void AssertNoSecret(string text)
    {
        Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeConfigHandler.ProtectedPrefix, text, StringComparison.Ordinal);
        Assert.DoesNotContain("bindPasswordProtected", text, StringComparison.Ordinal);
    }

    private Task<string?> StoredConfigAsync(Guid id) =>
        host.Database.ScalarAsync<string>("SELECT config FROM identity_sources WHERE id = @id;", Ct, new SqlParameter("@id", id));

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string path, string? body) =>
        AdminAuthorizationTests.SendAsync(client, method, path, body);
}
