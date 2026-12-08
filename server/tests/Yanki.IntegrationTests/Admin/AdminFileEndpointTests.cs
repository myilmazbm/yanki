using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;
using Yanki.Data.Modeling;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Files.Uploads;
using Yanki.IntegrationTests.Host;
using Yanki.Server.AdminFiles;
using static Yanki.IntegrationTests.Files.Uploads.UploadClient;

namespace Yanki.IntegrationTests.Admin;

/// <summary>
/// The admin file routes (m4-admin-files) on real nodes (<see cref="UploadNode"/>: the production composition root, real
/// SQL, a local folder as the share): a policy change reaches the upload path of the node that wrote it at once and of
/// another node within the policy reader's cache time, is audited with who, from what and to what, and a policy the upload
/// path could not honour is refused whole; two writers from the same read cannot overwrite each other silently; the
/// scanner read names every worker node and which holds no proof; a list pages across a boundary by its cursor from its
/// filtered index and carries only what its purpose needs (never a name, conversation or message). Who may call the
/// routes at all: <c>AdminAuthorizationTests</c> (these routes are in its table).
/// </summary>
public sealed class AdminFileEndpointTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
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
        var trail = new NodeLogTrail(output);
        try
        {
            a = await UploadNode.StartAsync(fixture.ConnectionString, share, "admin-files-a-" + suffix);
            trail.Watch("A", a.LogDirectory);
            b = await UploadNode.StartAsync(fixture.ConnectionString, share, "admin-files-b-" + suffix);
            trail.Watch("B", b.LogDirectory);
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
            string revision = initial.Json.GetProperty("revision").GetString()!;
            Assert.Equal(201, (await OpenTwoMiBAsync(uploaderOnB, conversation)).Status);

            // The limit goes down to 1 MiB on node A.
            string body = PolicyBody("1048576", """["exe","ps1"]""", allow: false, revision);
            Answer written = await SendAsync(adminOnA, "PUT", "/api/v1/admin/files/policy", body);
            Assert.Equal(200, written.Status);
            Assert.Equal("1048576", written.Json.GetProperty("maxFileBytes").GetString());
            revision = written.Json.GetProperty("revision").GetString()!;

            // Node A applies it to the next open; node B once its cached read ages out (FilePolicyReader.CacheFor).
            Answer onA = await OpenTwoMiBAsync(uploaderOnA, conversation);
            Assert.Equal((422, "limit_exceeded"), (onA.Status, onA.Code));
            var waited = Stopwatch.StartNew();
            TimeSpan limit = Yanki.Files.FilePolicyReader.CacheFor + TimeSpan.FromSeconds(10);
            var unavailable = new List<string>();
            while (true)
            {
                Answer onB = await OpenTwoMiBAsync(uploaderOnB, conversation);
                if (onB.Status == 422)
                {
                    Assert.Equal("limit_exceeded", onB.Code);
                    break;
                }

                Assert.True(
                    waited.Elapsed < limit,
                    $"node B still applies the old limit (last answer {onB.Status} {onB.Body}; {unavailable.Count} answer(s) were 503 meanwhile)");
                if (onB.Status == 503)
                {
                    // Temporarily unavailable (docs/protocol.md "Hata eşlemesi": a client tries again after a pause), for
                    // example the session lookup of a node whose SQL answers slowly. Within the loop's own time limit only.
                    Assert.True(onB.Code == "unavailable", $"open on B: {onB.Status} {onB.Body}");
                    unavailable.Add(Retried("open", waited.Elapsed));
                    await Task.Delay(TimeSpan.FromSeconds(1));
                    continue;
                }

                Assert.True(onB.Status == 201, $"open on B after {waited.Elapsed.TotalSeconds:0.0} s: {onB.Status} {onB.Body}");

                // The opened upload is cancelled, not left behind; the cancel meets the same slow session lookup the open can.
                Guid opened = onB.Upload.GetProperty("id").GetGuid();
                while (true)
                {
                    Answer cancelled = await CancelAsync(uploaderOnB, opened);
                    if (cancelled.Status == 204)
                    {
                        break;
                    }

                    Assert.True(
                        cancelled.Status == 503 && cancelled.Code == "unavailable" && waited.Elapsed < limit,
                        $"cancel on B after {waited.Elapsed.TotalSeconds:0.0} s: {cancelled.Status} {cancelled.Body}");
                    unavailable.Add(Retried("cancel", waited.Elapsed));
                    await Task.Delay(TimeSpan.FromSeconds(1));
                }

                await Task.Delay(TimeSpan.FromSeconds(1));
            }

            if (unavailable.Count > 0)
            {
                // The run says it needed a retry, and the nodes' warnings say which 503 it was (the session lookup and SQL
                // log other events than the share being reported down): the same trail a failure writes.
                string retried = string.Create(
                    CultureInfo.InvariantCulture,
                    $"WARNING: node B answered 503 unavailable {unavailable.Count} time(s) during the wait ({string.Join(", ", unavailable)}) and the test tried again; the nodes' logs follow in the test's output.");
                output.WriteLine(retried);
                await Console.Error.WriteLineAsync(retried);
                trail.Write();
            }

            // The audit row: who, from what (the defaults: no row before), to what; the same values again write none.
            Assert.Equal(200, (await SendAsync(adminOnA, "PUT", "/api/v1/admin/files/policy", PolicyBody("1048576", """["exe","ps1"]""", allow: false, revision))).Status);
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

            // Above the ceiling (T13: the scanner's proven size), one field missing, or no revision (a script cannot skip
            // the check): 400, nothing stored, no audit row.
            Answer above = await SendAsync(adminOnA, "PUT", "/api/v1/admin/files/policy", PolicyBody("134217729", """["exe"]""", allow: true, revision));
            Answer partial = await SendAsync(
                adminOnA,
                "PUT",
                "/api/v1/admin/files/policy",
                $$"""{"maxFileBytes":"2097152","blockedExtensions":["exe"],"revision":"{{revision}}"}""");
            Answer unbased = await SendAsync(
                adminOnA,
                "PUT",
                "/api/v1/admin/files/policy",
                """{"maxFileBytes":"2097152","blockedExtensions":["exe"],"unscannedDownloadAllowed":true}""");
            Assert.Equal((400, 400, 400), (above.Status, partial.Status, unbased.Status));
            Answer after = await SendAsync(adminOnA, "GET", "/api/v1/admin/files/policy");
            Assert.Equal("1048576", after.Json.GetProperty("maxFileBytes").GetString());
            Assert.False(after.Json.GetProperty("unscannedDownloadAllowed").GetBoolean());
            Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE action = N'file_policy.update'", CancellationToken.None));
        }
        catch (Exception) when (trail.WriteOnFailure())
        {
            throw;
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
    public async Task Two_administrators_writing_from_the_same_read_one_wins_and_the_other_is_refused_with_the_stored_policy()
    {
        string share = Path.Combine(Path.GetTempPath(), "yanki-tests", "admin-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(share);
        string suffix = Guid.NewGuid().ToString("N")[..6];
        UploadNode? node = null;
        try
        {
            node = await UploadNode.StartAsync(fixture.ConnectionString, share, "admin-writers-" + suffix);
            Guid[] admins = await fixture.CreateUsersAsync(2, "admin-writers-" + suffix + "-", CancellationToken.None);
            foreach (Guid admin in admins)
            {
                await fixture.ScalarAsync<int>(
                    "UPDATE users SET is_org_admin_granted = 1 WHERE id = @id; SELECT 0;",
                    CancellationToken.None,
                    new SqlParameter("@id", admin));
            }

            using HttpClient first = node.Http(await node.IssueTokenAsync(admins[0]));
            using HttpClient second = node.Http(await node.IssueTokenAsync(admins[1]));
            int auditBefore = await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE action = N'file_policy.update'", CancellationToken.None);

            // Both read the same policy, then both write a different one at the same moment: the writes serialize on the
            // row's lock, the first commits and the second finds a revision that is no longer stored.
            string read = (await SendAsync(first, "GET", "/api/v1/admin/files/policy")).Json.GetProperty("revision").GetString()!;
            Answer[] answers = await Task.WhenAll(
                SendAsync(first, "PUT", "/api/v1/admin/files/policy", PolicyBody("2097152", """["exe"]""", allow: false, read)),
                SendAsync(second, "PUT", "/api/v1/admin/files/policy", PolicyBody("3145728", """["bat"]""", allow: true, read)));
            Assert.Equal([200, 409], answers.Select(static a => a.Status).Order());
            Answer won = answers.Single(static a => a.Status == 200);
            Answer refused = answers.Single(static a => a.Status == 409);

            // The refusal carries the stored policy (the winner's) with its revision, so the screen can show it.
            JsonElement current = refused.Json.GetProperty("current");
            Assert.Equal(won.Json.GetProperty("maxFileBytes").GetString(), current.GetProperty("maxFileBytes").GetString());
            Assert.Equal(won.Json.GetProperty("revision").GetString(), current.GetProperty("revision").GetString());
            Assert.Equal(409, refused.Json.GetProperty("status").GetInt32());
            Answer stored = await SendAsync(first, "GET", "/api/v1/admin/files/policy");
            Assert.Equal(won.Json.GetProperty("revision").GetString(), stored.Json.GetProperty("revision").GetString());
            Assert.Equal(auditBefore + 1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE action = N'file_policy.update'", CancellationToken.None));
        }
        finally
        {
            if (node is not null)
            {
                await node.DisposeAsync();
            }

            await fixture.ScalarAsync<int>("DELETE FROM file_policy; SELECT 0;", CancellationToken.None);
            Host.RoleHost.DeleteDataDirectory(share);
        }
    }

    [RequiresSqlServerFact]
    public async Task The_scanner_read_names_every_worker_node_and_says_plainly_which_holds_no_proof()
    {
        string share = Path.Combine(Path.GetTempPath(), "yanki-tests", "admin-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(share);
        string suffix = Guid.NewGuid().ToString("N")[..6];
        string proven = "scan-proven-" + suffix;
        string unproven = "scan-none-" + suffix;
        string apiOnly = "scan-api-" + suffix;
        UploadNode? node = null;
        try
        {
            node = await UploadNode.StartAsync(fixture.ConnectionString, share, "admin-scanners-" + suffix);
            Guid admin = (await fixture.CreateUsersAsync(1, "admin-scanners-" + suffix + "-", CancellationToken.None))[0];
            await fixture.ScalarAsync<int>(
                "UPDATE users SET is_org_admin_granted = 1 WHERE id = @id; SELECT 0;",
                CancellationToken.None,
                new SqlParameter("@id", admin));
            using HttpClient http = node.Http(await node.IssueTokenAsync(admin));

            // Two worker nodes seen now (one also api), one api-only node; a proof made a day ago for 128 MiB on the first.
            await fixture.ScalarAsync<int>(
                """
                DECLARE @now datetime2(3) = SYSUTCDATETIME();
                INSERT INTO cluster_nodes (node_id, host_name, grpc_port, version, roles, started_at, last_seen_at)
                VALUES (@proven, N'w1.corp.example', 0, N'1.0.0', 3, @now, @now),
                       (@unproven, N'w2.corp.example', 0, N'1.0.0', 2, @now, @now),
                       (@api, N'a1.corp.example', 0, N'1.0.0', 1, @now, @now);
                INSERT INTO scanner_proofs (node_id, provider, provider_version, proven_size_bytes, detected, checked_at)
                VALUES (@proven, N'Microsoft Defender Antivirus', N'4.18.1', 134217728, 1, DATEADD(day, -1, @now));
                SELECT 0;
                """,
                CancellationToken.None,
                new SqlParameter("@proven", proven),
                new SqlParameter("@unproven", unproven),
                new SqlParameter("@api", apiOnly));

            Answer answer = await SendAsync(http, "GET", "/api/v1/admin/files/scanners");
            Assert.Equal(200, answer.Status);
            Assert.Equal("104857600", answer.Json.GetProperty("fileLimitBytes").GetString());
            Assert.Equal(30, answer.Json.GetProperty("proofMaxAgeDays").GetInt32());
            var nodes = answer.Json.GetProperty("nodes").EnumerateArray().ToDictionary(static n => n.GetProperty("nodeId").GetString()!);
            Assert.False(nodes.ContainsKey(apiOnly));

            JsonElement holds = nodes[proven];
            Assert.True(holds.GetProperty("alive").GetBoolean());
            Assert.True(holds.GetProperty("proofHolds").GetBoolean());
            JsonElement proof = holds.GetProperty("proof");
            Assert.Equal("134217728", proof.GetProperty("provenBytes").GetString());
            Assert.True(proof.GetProperty("coversLimit").GetBoolean());
            Assert.False(proof.GetProperty("expired").GetBoolean());
            Assert.Equal(
                proof.GetProperty("checkedAt").GetDateTimeOffset().AddDays(30),
                proof.GetProperty("expiresAt").GetDateTimeOffset());

            JsonElement none = nodes[unproven];
            Assert.True(none.GetProperty("alive").GetBoolean());
            Assert.False(none.GetProperty("proofHolds").GetBoolean());
            Assert.False(none.TryGetProperty("proof", out _));
        }
        finally
        {
            if (node is not null)
            {
                await node.DisposeAsync();
            }

            await fixture.ScalarAsync<int>(
                "DELETE FROM scanner_proofs WHERE node_id IN (@a, @b, @c); DELETE FROM cluster_nodes WHERE node_id IN (@a, @b, @c); SELECT 0;",
                CancellationToken.None,
                new SqlParameter("@a", proven),
                new SqlParameter("@b", unproven),
                new SqlParameter("@c", apiOnly));
            Host.RoleHost.DeleteDataDirectory(share);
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
            Guid failed = await InsertAsync(scanStatus: 3, t.AddMinutes(2), conversation, uploader, message: Guid.CreateVersion7(), detail: 1, node: "worker-1");
            Guid[] expected = [.. new[] { tieA, tieB }.OrderByDescending(static id => Convert.ToHexString(MessageIdStorage.ToBytes(id)), StringComparer.Ordinal), oldest];

            Answer first = await SendAsync(http, "GET", "/api/v1/admin/files?state=harmful&limit=2");
            Assert.Equal(200, first.Status);
            string cursor = first.Json.GetProperty("nextCursor").GetString()!;
            Answer second = await SendAsync(http, "GET", $"/api/v1/admin/files?state=harmful&limit=2&cursor={cursor}");
            Assert.Equal(200, second.Status);
            Assert.False(second.Json.TryGetProperty("nextCursor", out _));
            Assert.Equal(expected, Ids(first).Concat(Ids(second)));

            // The harmful list is a security record: sender, SHA-256, content state; never a name, conversation or message.
            JsonElement last = second.Json.GetProperty("files")[0];
            Assert.Equal("ATTACHMENT_STATE_HARMFUL", last.GetProperty("state").GetString());
            Assert.Equal(uploader, last.GetProperty("uploaderId").GetGuid());
            Assert.Equal(new string('a', 64), last.GetProperty("sha256").GetString());
            Assert.False(last.TryGetProperty("detail", out _));
            string harmfulBodies = first.Body + second.Body;
            Assert.DoesNotContain("gizli-rapor", harmfulBodies, StringComparison.Ordinal);
            Assert.DoesNotContain(conversation.ToString("D"), harmfulBodies, StringComparison.Ordinal);
            Assert.DoesNotContain(message.ToString("D"), harmfulBodies, StringComparison.Ordinal);

            // The other lists are an operational signal: why and where, but no sender, no SHA-256, no conversation, no message.
            Answer signal = await SendAsync(http, "GET", "/api/v1/admin/files?state=failed");
            JsonElement row = Assert.Single(signal.Json.GetProperty("files").EnumerateArray());
            Assert.Equal(failed, row.GetProperty("id").GetGuid());
            Assert.Equal("scanner-error", row.GetProperty("detail").GetString());
            Assert.Equal("worker-1", row.GetProperty("node").GetString());
            Assert.Equal(
                ["createdAt", "detail", "id", "mediaType", "node", "scannedAt", "size", "state"],
                row.EnumerateObject().Select(static p => p.Name).Order(StringComparer.Ordinal));

            // A cursor is bound to its state's list.
            Assert.Equal(400, (await SendAsync(http, "GET", $"/api/v1/admin/files?state=failed&cursor={cursor}")).Status);
            Assert.Equal(400, (await SendAsync(http, "GET", "/api/v1/admin/files")).Status);

            // Every page is one seek of the filtered index, in its order (no sort). The harmful list is covered by it; the
            // other two look up the reason and the node by the clustered key, one lookup per row of the bounded page.
            foreach (AdminFileListState state in new[] { AdminFileListState.Harmful, AdminFileListState.NotScanned })
            {
                foreach (bool afterCursor in new[] { false, true })
                {
                    string plan = await PlanAsync(AdminFileStore.ListStatement(state, afterCursor), t);
                    Assert.Contains("IX_attachments_by_state", plan, StringComparison.Ordinal);
                    Assert.DoesNotContain("PhysicalOp=\"Sort\"", plan, StringComparison.Ordinal);
                    Assert.DoesNotContain("PhysicalOp=\"Clustered Index Scan\"", plan, StringComparison.Ordinal);
                    if (state == AdminFileListState.Harmful)
                    {
                        Assert.DoesNotContain("PhysicalOp=\"Key Lookup\"", plan, StringComparison.Ordinal);
                    }
                }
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

    private static string Retried(string what, TimeSpan at) =>
        string.Create(CultureInfo.InvariantCulture, $"{what} at {at.TotalSeconds:0.0} s");

    private static string PolicyBody(string maxFileBytes, string blockedJson, bool allow, string revision) =>
        $$"""{"maxFileBytes":"{{maxFileBytes}}","blockedExtensions":{{blockedJson}},"unscannedDownloadAllowed":{{(allow ? "true" : "false")}},"revision":"{{revision}}"}""";

    private static Guid[] Ids(Answer answer) =>
        answer.Json.GetProperty("files").EnumerateArray().Select(static f => f.GetProperty("id").GetGuid()).ToArray();

    private async Task<Guid> InsertAsync(
        byte scanStatus,
        DateTime createdAt,
        Guid conversation,
        Guid uploader,
        Guid? message = null,
        Guid? thumbnailOf = null,
        bool contentDeleted = false,
        byte? detail = null,
        string? node = null)
    {
        Guid id = Guid.CreateVersion7();
        await fixture.ScalarAsync<int>(
            """
            INSERT INTO attachments (id, kind, thumbnail_of, conversation_id, uploader_id, message_id, position, object_key, stored_at,
                                     file_name, media_type, size_bytes, sha256, scan_status, scan_detail, scanned_at, scanned_by,
                                     has_preview, created_at, content_deleted_at)
            VALUES (@id, @kind, @thumb, @conversation, @uploader, @message, @position, @key, @at,
                    N'gizli-rapor.pdf', 'application/pdf', 1234, @sha, @status, @detail, @at, @node, 0, @at, @deleted);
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
            new SqlParameter("@detail", System.Data.SqlDbType.TinyInt) { Value = detail is { } d ? d : DBNull.Value },
            new SqlParameter("@node", System.Data.SqlDbType.NVarChar, 128) { Value = node is null ? DBNull.Value : node },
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
