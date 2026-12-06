using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Yanki.Data.Modeling;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Files.Uploads;
using Yanki.Server.AdminFiles;
using static Yanki.IntegrationTests.Files.Uploads.UploadClient;

namespace Yanki.IntegrationTests.Admin;

/// <summary>
/// The admin file routes (m4-admin-files) on real nodes (<see cref="UploadNode"/>: the production composition root, real
/// SQL, a local folder as the share): a policy change reaches the upload path of the node that wrote it at once and of
/// another node within the policy reader's cache time, is audited with who, from what and to what, and a policy the upload
/// path could not honour is refused whole; a list pages across a boundary by its cursor from its filtered index, never
/// carries a name. Who may call the routes at all: <c>AdminAuthorizationTests</c> (these routes are in its table).
/// </summary>
public sealed class AdminFileEndpointTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private const long OneMiB = 1024 * 1024;

    [RequiresSqlServerFact]
    public async Task A_policy_change_is_audited_reaches_both_nodes_and_one_above_the_ceiling_is_refused_whole()
    {
        string share = Path.Combine(Path.GetTempPath(), "yanki-tests", "admin-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(share);
        string suffix = Guid.NewGuid().ToString("N")[..6];
        UploadNode? a = null;
        UploadNode? b = null;
        try
        {
            a = await UploadNode.StartAsync(fixture.ConnectionString, share, "admin-files-a-" + suffix);
            b = await UploadNode.StartAsync(fixture.ConnectionString, share, "admin-files-b-" + suffix);
            Guid[] users = await fixture.CreateUsersAsync(2, "admin-files-" + suffix + "-", CancellationToken.None);
            Guid admin = users[0];
            Guid uploader = users[1];
            await fixture.ScalarAsync<int>(
                "UPDATE users SET is_org_admin_granted = 1 WHERE id = @id; SELECT 0;",
                CancellationToken.None,
                new SqlParameter("@id", admin));
            using HttpClient adminOnA = a.Http(await a.IssueTokenAsync(admin));
            string uploaderToken = await a.IssueTokenAsync(uploader);
            using HttpClient uploaderOnA = a.Http(uploaderToken);
            using HttpClient uploaderOnB = b.Http(uploaderToken);
            Guid conversation = await CreateGroupAsync(uploaderOnA, admin);

            // No row yet: the contract's defaults. Node B reads (and caches) them with an open of 2 MiB.
            Answer initial = await SendAsync(adminOnA, "GET", "/api/v1/admin/files/policy");
            Assert.Equal(200, initial.Status);
            Assert.Equal("104857600", initial.Json.GetProperty("maxFileBytes").GetString());
            Assert.False(initial.Json.GetProperty("unscannedDownloadAllowed").GetBoolean());
            Assert.Equal(201, (await OpenTwoMiBAsync(uploaderOnB, conversation)).Status);

            // The limit goes down to 1 MiB on node A.
            string body = """{"maxFileBytes":"1048576","blockedExtensions":["exe","ps1"],"unscannedDownloadAllowed":false}""";
            Answer written = await SendAsync(adminOnA, "PUT", "/api/v1/admin/files/policy", body);
            Assert.Equal(200, written.Status);
            Assert.Equal("1048576", written.Json.GetProperty("maxFileBytes").GetString());

            // Node A applies it to the next open; node B once its cached read ages out (FilePolicyReader.CacheFor).
            Answer onA = await OpenTwoMiBAsync(uploaderOnA, conversation);
            Assert.Equal((422, "limit_exceeded"), (onA.Status, onA.Code));
            var waited = Stopwatch.StartNew();
            while (true)
            {
                Answer onB = await OpenTwoMiBAsync(uploaderOnB, conversation);
                if (onB.Status == 422)
                {
                    Assert.Equal("limit_exceeded", onB.Code);
                    break;
                }

                Assert.Equal(201, onB.Status);
                Assert.True(waited.Elapsed < Yanki.Files.FilePolicyReader.CacheFor + TimeSpan.FromSeconds(10), "node B still applies the old limit");
                await CancelAsync(uploaderOnB, onB.Upload.GetProperty("id").GetGuid());
                await Task.Delay(TimeSpan.FromSeconds(1));
            }

            // The audit row: who, from what (the defaults: no row before), to what; the same values again write none.
            Assert.Equal(200, (await SendAsync(adminOnA, "PUT", "/api/v1/admin/files/policy", body)).Status);
            (Guid? actor, string? data) = await AuditAsync();
            Assert.Equal(admin, actor);
            using (var audit = JsonDocument.Parse(data!))
            {
                JsonElement root = audit.RootElement;
                Assert.Equal("104857600", root.GetProperty("from").GetProperty("maxFileBytes").GetString());
                Assert.True(root.GetProperty("fromDefault").GetBoolean());
                Assert.Equal("1048576", root.GetProperty("to").GetProperty("maxFileBytes").GetString());
                Assert.Equal(["exe", "ps1"], root.GetProperty("to").GetProperty("blockedExtensions").EnumerateArray().Select(static e => e.GetString()));
                Assert.Contains("lnk", root.GetProperty("removed").EnumerateArray().Select(static e => e.GetString()));
            }

            // Above the ceiling (T13: the scanner's proven size), or one field missing: 400, nothing stored, no audit row.
            Answer above = await SendAsync(
                adminOnA,
                "PUT",
                "/api/v1/admin/files/policy",
                """{"maxFileBytes":"134217729","blockedExtensions":["exe"],"unscannedDownloadAllowed":true}""");
            Answer partial = await SendAsync(adminOnA, "PUT", "/api/v1/admin/files/policy", """{"maxFileBytes":"2097152","blockedExtensions":["exe"]}""");
            Assert.Equal((400, 400), (above.Status, partial.Status));
            Answer after = await SendAsync(adminOnA, "GET", "/api/v1/admin/files/policy");
            Assert.Equal("1048576", after.Json.GetProperty("maxFileBytes").GetString());
            Assert.False(after.Json.GetProperty("unscannedDownloadAllowed").GetBoolean());
            Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE action = N'file_policy.update'", CancellationToken.None));
        }
        finally
        {
            if (a is not null)
            {
                await a.DisposeAsync();
            }

            if (b is not null)
            {
                await b.DisposeAsync();
            }

            await fixture.ScalarAsync<int>("DELETE FROM file_policy; SELECT 0;", CancellationToken.None);
            Host.RoleHost.DeleteDataDirectory(share);
        }

        async Task<(Guid? Actor, string? Data)> AuditAsync()
        {
            await using SqlConnection connection = await fixture.OpenAsync(CancellationToken.None);
            await using var command = new SqlCommand(
                "SELECT actor_id, data, COUNT(*) OVER () FROM audit_logs WHERE action = N'file_policy.update' AND target_type = N'file_policy' AND target_id = N'1';",
                connection);
            await using SqlDataReader reader = await command.ExecuteReaderAsync(CancellationToken.None);
            Assert.True(await reader.ReadAsync(CancellationToken.None));
            Assert.Equal(1, reader.GetInt32(2));
            return (reader.GetGuid(0), reader.GetString(1));
        }
    }

    [RequiresSqlServerFact]
    public async Task A_list_pages_across_its_boundary_from_its_index_and_never_shows_a_name()
    {
        string share = Path.Combine(Path.GetTempPath(), "yanki-tests", "admin-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(share);
        string suffix = Guid.NewGuid().ToString("N")[..6];
        UploadNode? node = null;
        try
        {
            node = await UploadNode.StartAsync(fixture.ConnectionString, share, "admin-list-" + suffix);
            Guid admin = (await fixture.CreateUsersAsync(1, "admin-list-" + suffix + "-", CancellationToken.None))[0];
            await fixture.ScalarAsync<int>(
                "UPDATE users SET is_org_admin_granted = 1 WHERE id = @id; SELECT 0;",
                CancellationToken.None,
                new SqlParameter("@id", admin));
            using HttpClient http = node.Http(await node.IssueTokenAsync(admin));

            // Three harmful files, two completed in the same millisecond (the id breaks the tie), one bound to a message;
            // a harmful thumbnail and a file that could not be scanned, neither of which belongs to the list.
            var t = new DateTime(2031, 1, 2, 3, 4, 5, 678, DateTimeKind.Utc);
            Guid conversation = Guid.NewGuid();
            Guid uploader = Guid.NewGuid();
            Guid message = Guid.CreateVersion7();
            Guid oldest = await InsertAsync(scanStatus: 2, t.AddMinutes(-1), conversation, uploader, message: message);
            Guid tieA = await InsertAsync(scanStatus: 2, t, conversation, uploader);
            Guid tieB = await InsertAsync(scanStatus: 2, t, conversation, uploader, contentDeleted: true);
            await InsertAsync(scanStatus: 2, t.AddMinutes(1), conversation, uploader, thumbnailOf: oldest);
            await InsertAsync(scanStatus: 3, t.AddMinutes(2), conversation, uploader);
            Guid[] expected = [.. new[] { tieA, tieB }.OrderByDescending(static id => Convert.ToHexString(MessageIdStorage.ToBytes(id)), StringComparer.Ordinal), oldest];

            Answer first = await SendAsync(http, "GET", "/api/v1/admin/files?state=harmful&limit=2");
            Assert.Equal(200, first.Status);
            string cursor = first.Json.GetProperty("nextCursor").GetString()!;
            Answer second = await SendAsync(http, "GET", $"/api/v1/admin/files?state=harmful&limit=2&cursor={cursor}");
            Assert.Equal(200, second.Status);
            Assert.False(second.Json.TryGetProperty("nextCursor", out _));
            Assert.Equal(expected, Ids(first).Concat(Ids(second)));

            JsonElement last = second.Json.GetProperty("files")[0];
            Assert.Equal(message, last.GetProperty("messageId").GetGuid());
            Assert.Equal("ATTACHMENT_STATE_HARMFUL", last.GetProperty("state").GetString());
            Assert.Equal(new string('a', 64), last.GetProperty("sha256").GetString());
            Assert.DoesNotContain("gizli-rapor", first.Body + second.Body, StringComparison.Ordinal);

            // A cursor is bound to its state's list.
            Assert.Equal(400, (await SendAsync(http, "GET", $"/api/v1/admin/files?state=failed&cursor={cursor}")).Status);
            Assert.Equal(400, (await SendAsync(http, "GET", "/api/v1/admin/files")).Status);

            // Every page is one seek of the filtered index, in its order (no sort, no key lookup).
            foreach (bool afterCursor in new[] { false, true })
            {
                string plan = await PlanAsync(AdminFileStore.ListStatement(AdminFileListState.NotScanned, afterCursor), t);
                Assert.Contains("IX_attachments_by_state", plan, StringComparison.Ordinal);
                Assert.DoesNotContain("PhysicalOp=\"Sort\"", plan, StringComparison.Ordinal);
                Assert.DoesNotContain("PhysicalOp=\"Key Lookup\"", plan, StringComparison.Ordinal);
            }
        }
        finally
        {
            if (node is not null)
            {
                await node.DisposeAsync();
            }

            Host.RoleHost.DeleteDataDirectory(share);
        }
    }

    private static Task<Answer> OpenTwoMiBAsync(HttpClient http, Guid conversation) =>
        OpenAsync(http, new { conversationId = conversation, name = "sunum.pdf", mediaType = "application/pdf", size = (2 * OneMiB).ToString(CultureInfo.InvariantCulture) });

    private static Guid[] Ids(Answer answer) =>
        answer.Json.GetProperty("files").EnumerateArray().Select(static f => f.GetProperty("id").GetGuid()).ToArray();

    private async Task<Guid> InsertAsync(
        byte scanStatus,
        DateTime createdAt,
        Guid conversation,
        Guid uploader,
        Guid? message = null,
        Guid? thumbnailOf = null,
        bool contentDeleted = false)
    {
        Guid id = Guid.CreateVersion7();
        await fixture.ScalarAsync<int>(
            """
            INSERT INTO attachments (id, kind, thumbnail_of, conversation_id, uploader_id, message_id, position, object_key, stored_at,
                                     file_name, media_type, size_bytes, sha256, scan_status, scanned_at, has_preview, created_at,
                                     content_deleted_at)
            VALUES (@id, @kind, @thumb, @conversation, @uploader, @message, @position, @key, @at,
                    N'gizli-rapor.pdf', 'application/pdf', 1234, @sha, @status, @at, 0, @at, @deleted);
            SELECT 0;
            """,
            CancellationToken.None,
            Binary("@id", id),
            new SqlParameter("@kind", thumbnailOf is null ? (byte)0 : (byte)1),
            Binary("@thumb", thumbnailOf),
            new SqlParameter("@conversation", conversation),
            new SqlParameter("@uploader", uploader),
            Binary("@message", message),
            new SqlParameter("@position", System.Data.SqlDbType.TinyInt) { Value = message is null ? DBNull.Value : (byte)0 },
            new SqlParameter("@key", "files/test/" + id.ToString("N")),
            new SqlParameter("@at", System.Data.SqlDbType.DateTime2) { Scale = 3, Value = createdAt },
            new SqlParameter("@sha", System.Data.SqlDbType.Binary, 32) { Value = Enumerable.Repeat((byte)0xAA, 32).ToArray() },
            new SqlParameter("@status", scanStatus),
            new SqlParameter("@deleted", System.Data.SqlDbType.DateTime2) { Scale = 3, Value = contentDeleted ? createdAt : DBNull.Value });
        return id;
    }

    private static SqlParameter Binary(string name, Guid? id) =>
        new(name, System.Data.SqlDbType.Binary, 16) { Value = id is { } value ? MessageIdStorage.ToBytes(value) : DBNull.Value };

    // The actual plan of the statement (STATISTICS XML), with the parameters the store sends.
    private async Task<string> PlanAsync(string sql, DateTime at)
    {
        await using SqlConnection connection = await fixture.OpenAsync(CancellationToken.None);
        await using (var on = new SqlCommand("SET STATISTICS XML ON;", connection))
        {
            await on.ExecuteNonQueryAsync(CancellationToken.None);
        }

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@take", System.Data.SqlDbType.Int).Value = 101;
        command.Parameters.Add(new SqlParameter("@at", System.Data.SqlDbType.DateTime2) { Scale = 3, Value = at });
        command.Parameters.Add(Binary("@id", Guid.CreateVersion7()));
        await using SqlDataReader reader = await command.ExecuteReaderAsync(CancellationToken.None);
        do
        {
            while (await reader.ReadAsync(CancellationToken.None))
            {
                if (reader.FieldCount == 1 && reader.GetName(0).StartsWith("Microsoft SQL Server", StringComparison.Ordinal))
                {
                    return XDocument.Parse(reader.GetString(0)).ToString(SaveOptions.DisableFormatting);
                }
            }
        }
        while (await reader.NextResultAsync(CancellationToken.None));

        throw new InvalidOperationException("No plan was returned.");
    }
}
