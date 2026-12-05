using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yanki.Data.Migrations
{
    /// <inheritdoc />
    /// <remarks>
    /// The one migration of M4 (m4-files-store; docs/data-model.md "M4Files göçü"). New tables: upload_sessions,
    /// upload_parts, scanner_proofs, file_share_checks, file_policy, desktop_releases, desktop_update_envelopes. Of the
    /// message hot path's tables only one index changes: <c>IX_conversation_members_user_id</c> gains <c>joined_at</c> in
    /// its INCLUDE list (m4-contract-list: the /sync row carries joinedAt; without it every membership row costs a key
    /// lookup). Hand edit: that index is rebuilt in one statement with DROP_EXISTING, so it is never absent; the rebuild
    /// reads every membership row, so its time grows with the table. Hand edit: <c>attachments</c> is dropped and created
    /// again in its M4 shape instead of EF's column-by-column alter (which cannot change the type of the primary key
    /// column). The table has been empty since the first migration (no code before M4 writes it); the migration stops
    /// with THROW, changing nothing, if it finds a row. Down drops the M4 tables and their rows and creates the M3 shape
    /// of <c>attachments</c> again (empty): M3 code reads none of it.
    /// </remarks>
    public partial class M4Files : Migration
    {
        /// <summary>The migration id.</summary>
        public const string Id = "20261205190737_M4Files";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                IF EXISTS (SELECT 1 FROM [attachments])
                    THROW 50000, N'M4Files: the attachments table holds rows, but no code before M4 writes it. Nothing was changed; find out what wrote them before you migrate.', 1;
                """);
            migrationBuilder.DropTable(name: "attachments");

            migrationBuilder.CreateTable(
                name: "attachments",
                columns: table => new
                {
                    id = table.Column<byte[]>(type: "binary(16)", fixedLength: true, nullable: false),
                    kind = table.Column<byte>(type: "tinyint", nullable: false),
                    thumbnail_of = table.Column<byte[]>(type: "binary(16)", fixedLength: true, nullable: true),
                    conversation_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    uploader_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    message_id = table.Column<byte[]>(type: "binary(16)", fixedLength: true, nullable: true),
                    position = table.Column<byte>(type: "tinyint", nullable: true),
                    object_key = table.Column<string>(type: "varchar(200)", unicode: false, maxLength: 200, nullable: false, collation: "Latin1_General_100_BIN2"),
                    stored_at = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    file_name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    media_type = table.Column<string>(type: "varchar(100)", unicode: false, maxLength: 100, nullable: false),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    sha256 = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: true),
                    scan_status = table.Column<byte>(type: "tinyint", nullable: false),
                    scan_detail = table.Column<byte>(type: "tinyint", nullable: true),
                    scanned_at = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    scanned_by = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    has_preview = table.Column<bool>(type: "bit", nullable: false),
                    placeholder = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true, collation: "Latin1_General_100_BIN2"),
                    width = table.Column<int>(type: "int", nullable: true),
                    height = table.Column<int>(type: "int", nullable: true),
                    created_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    deleted_at = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    content_deleted_at = table.Column<DateTime>(type: "datetime2(3)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_attachments", x => x.id)
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("ck_attachments_binding", "([message_id] IS NULL AND [position] IS NULL) OR ([message_id] IS NOT NULL AND [position] < 10 AND [kind] = 0)");
                    table.CheckConstraint("ck_attachments_dimensions", "([width] IS NULL AND [height] IS NULL) OR ([width] BETWEEN 1 AND 65535 AND [height] BETWEEN 1 AND 65535)");
                    table.CheckConstraint("ck_attachments_size", "[size_bytes] >= 0");
                    table.CheckConstraint("ck_attachments_thumbnail", "([kind] = 0 AND [thumbnail_of] IS NULL) OR ([kind] = 1 AND [thumbnail_of] IS NOT NULL)");
                });

            migrationBuilder.CreateTable(
                name: "desktop_releases",
                columns: table => new
                {
                    version = table.Column<string>(type: "varchar(13)", unicode: false, maxLength: 13, nullable: false, collation: "Latin1_General_100_BIN2"),
                    package = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    package_size = table.Column<long>(type: "bigint", nullable: false),
                    package_sha256 = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    published_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    withdrawn_at = table.Column<DateTime>(type: "datetime2(3)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_desktop_releases", x => x.version)
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("ck_desktop_releases_package", "[package_size] >= 1");
                });

            migrationBuilder.CreateTable(
                name: "desktop_update_envelopes",
                columns: table => new
                {
                    sequence = table.Column<long>(type: "bigint", nullable: false),
                    key_id = table.Column<string>(type: "char(16)", unicode: false, fixedLength: true, maxLength: 16, nullable: false, collation: "Latin1_General_100_BIN2"),
                    manifest = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    signature = table.Column<byte[]>(type: "binary(64)", fixedLength: true, maxLength: 64, nullable: false),
                    version = table.Column<string>(type: "varchar(13)", unicode: false, maxLength: 13, nullable: true, collation: "Latin1_General_100_BIN2"),
                    stored_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_desktop_update_envelopes", x => x.sequence)
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("ck_desktop_update_envelopes_key_id", "LEN([key_id]) = 16 AND [key_id] NOT LIKE '%[^0-9a-f]%'");
                    table.CheckConstraint("ck_desktop_update_envelopes_sequence", "[sequence] >= 1");
                    table.ForeignKey(
                        name: "FK_desktop_update_envelopes_desktop_releases_version",
                        column: x => x.version,
                        principalTable: "desktop_releases",
                        principalColumn: "version",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "file_policy",
                columns: table => new
                {
                    id = table.Column<byte>(type: "tinyint", nullable: false),
                    max_file_bytes = table.Column<long>(type: "bigint", nullable: false),
                    blocked_extensions = table.Column<string>(type: "varchar(6600)", unicode: false, maxLength: 6600, nullable: false),
                    allow_unscanned_download = table.Column<bool>(type: "bit", nullable: false),
                    updated_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    updated_by = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_file_policy", x => x.id)
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("ck_file_policy_single_row", "[id] = 1");
                    table.CheckConstraint("ck_file_policy_size", "[max_file_bytes] BETWEEN 1 AND 134217728");
                });

            migrationBuilder.CreateTable(
                name: "file_share_checks",
                columns: table => new
                {
                    node_id = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    identity = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    available = table.Column<bool>(type: "bit", nullable: false),
                    failed_step = table.Column<byte>(type: "tinyint", nullable: true),
                    error_code = table.Column<int>(type: "int", nullable: true),
                    latency_ms = table.Column<int>(type: "int", nullable: true),
                    checked_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_file_share_checks", x => x.node_id)
                        .Annotation("SqlServer:Clustered", true);
                });

            migrationBuilder.CreateTable(
                name: "scanner_proofs",
                columns: table => new
                {
                    node_id = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    provider = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    provider_version = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    proven_size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    detected = table.Column<bool>(type: "bit", nullable: false),
                    checked_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_scanner_proofs", x => x.node_id)
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("ck_scanner_proofs_size", "[proven_size_bytes] >= 0");
                });

            migrationBuilder.CreateTable(
                name: "upload_sessions",
                columns: table => new
                {
                    id = table.Column<byte[]>(type: "binary(16)", fixedLength: true, nullable: false),
                    kind = table.Column<byte>(type: "tinyint", nullable: false),
                    thumbnail_of = table.Column<byte[]>(type: "binary(16)", fixedLength: true, nullable: true),
                    conversation_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    uploader_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    state = table.Column<byte>(type: "tinyint", nullable: false),
                    file_name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    media_type = table.Column<string>(type: "varchar(100)", unicode: false, maxLength: 100, nullable: false),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    part_size = table.Column<int>(type: "int", nullable: false),
                    part_count = table.Column<int>(type: "int", nullable: false),
                    placeholder = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true, collation: "Latin1_General_100_BIN2"),
                    width = table.Column<int>(type: "int", nullable: true),
                    height = table.Column<int>(type: "int", nullable: true),
                    created_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    expires_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_upload_sessions", x => x.id)
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("ck_upload_sessions_dimensions", "([width] IS NULL AND [height] IS NULL) OR ([width] BETWEEN 1 AND 65535 AND [height] BETWEEN 1 AND 65535)");
                    table.CheckConstraint("ck_upload_sessions_size", "[size_bytes] >= 0 AND [part_size] > 0 AND [part_count] >= 1");
                    table.CheckConstraint("ck_upload_sessions_thumbnail", "([kind] = 0 AND [thumbnail_of] IS NULL) OR ([kind] = 1 AND [thumbnail_of] IS NOT NULL)");
                });

            migrationBuilder.CreateTable(
                name: "upload_parts",
                columns: table => new
                {
                    session_id = table.Column<byte[]>(type: "binary(16)", fixedLength: true, nullable: false),
                    part_number = table.Column<int>(type: "int", nullable: false),
                    size_bytes = table.Column<int>(type: "int", nullable: false),
                    sha256 = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    received_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_upload_parts", x => new { x.session_id, x.part_number })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("ck_upload_parts_part", "[part_number] >= 1 AND [size_bytes] >= 0");
                    table.ForeignKey(
                        name: "FK_upload_parts_upload_sessions_session_id",
                        column: x => x.session_id,
                        principalTable: "upload_sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_attachments_deleted_at",
                table: "attachments",
                column: "deleted_at",
                filter: "[deleted_at] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_attachments_message_id_position",
                table: "attachments",
                columns: new[] { "message_id", "position" },
                filter: "[message_id] IS NOT NULL")
                .Annotation("SqlServer:Include", new[] { "kind", "file_name", "media_type", "size_bytes", "width", "height", "placeholder", "scan_status", "has_preview" });

            migrationBuilder.CreateIndex(
                name: "IX_attachments_object_key",
                table: "attachments",
                column: "object_key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_attachments_pending",
                table: "attachments",
                column: "created_at",
                filter: "[scan_status] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_attachments_by_state",
                table: "attachments",
                columns: new[] { "scan_status", "created_at" },
                filter: "[scan_status] IN (2, 3, 4)")
                .Annotation("SqlServer:Include", new[] { "kind", "conversation_id", "uploader_id", "message_id", "media_type", "size_bytes", "sha256", "scanned_at", "content_deleted_at" });

            migrationBuilder.CreateIndex(
                name: "IX_attachments_thumbnail_of",
                table: "attachments",
                column: "thumbnail_of",
                unique: true,
                filter: "[thumbnail_of] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_attachments_unbound",
                table: "attachments",
                column: "created_at",
                filter: "[message_id] IS NULL AND [kind] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_attachments_uploader_unbound",
                table: "attachments",
                columns: new[] { "uploader_id", "created_at" },
                filter: "[message_id] IS NULL")
                .Annotation("SqlServer:Include", new[] { "kind", "thumbnail_of", "size_bytes", "deleted_at" });

            migrationBuilder.CreateIndex(
                name: "IX_attachments_unstored",
                table: "attachments",
                column: "created_at",
                filter: "[stored_at] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_desktop_update_envelopes_version",
                table: "desktop_update_envelopes",
                column: "version");

            migrationBuilder.CreateIndex(
                name: "IX_upload_sessions_expires_at",
                table: "upload_sessions",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "IX_upload_sessions_uploader_open",
                table: "upload_sessions",
                columns: new[] { "uploader_id", "expires_at" },
                filter: "[state] = 0")
                .Annotation("SqlServer:Include", new[] { "size_bytes" });

            // Hand edit: EF would drop the index and create it again; DROP_EXISTING rebuilds it in one statement.
            migrationBuilder.Sql(MemberUserIndex(includeJoinedAt: true));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // M2Chat's INCLUDE list again.
            migrationBuilder.Sql(MemberUserIndex(includeJoinedAt: false));

            migrationBuilder.DropTable(name: "desktop_update_envelopes");
            migrationBuilder.DropTable(name: "desktop_releases");
            migrationBuilder.DropTable(name: "file_policy");
            migrationBuilder.DropTable(name: "file_share_checks");
            migrationBuilder.DropTable(name: "scanner_proofs");
            migrationBuilder.DropTable(name: "upload_parts");
            migrationBuilder.DropTable(name: "upload_sessions");
            migrationBuilder.DropTable(name: "attachments");

            // The M3 shape: Init's table with M2Chat's binary(16) message_id.
            migrationBuilder.CreateTable(
                name: "attachments",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    message_id = table.Column<byte[]>(type: "binary(16)", fixedLength: true, nullable: true),
                    conversation_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    uploader_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    object_key = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    file_name = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    mime_type = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    sha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    scan_status = table.Column<byte>(type: "tinyint", nullable: false),
                    scanned_at = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    preview_key = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    width = table.Column<int>(type: "int", nullable: true),
                    height = table.Column<int>(type: "int", nullable: true),
                    created_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_attachments", x => x.id)
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("ck_attachments_size", "[size_bytes] >= 0");
                });

            migrationBuilder.CreateIndex(
                name: "IX_attachments_message_id",
                table: "attachments",
                column: "message_id",
                filter: "[message_id] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_attachments_object_key",
                table: "attachments",
                column: "object_key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_attachments_scan_status_created_at",
                table: "attachments",
                columns: new[] { "scan_status", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_attachments_sha256",
                table: "attachments",
                column: "sha256");
        }

        private static string MemberUserIndex(bool includeJoinedAt) =>
            "CREATE INDEX [IX_conversation_members_user_id] ON [conversation_members] ([user_id]) " +
            "INCLUDE ([last_read_seq], [mention_count], [muted], [notify_level], [role], [visible_from_seq]" +
            (includeJoinedAt ? ", [joined_at]" : string.Empty) + ") WITH (DROP_EXISTING = ON);";
    }
}
