using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yanki.Data.Migrations
{
    /// <inheritdoc />
    /// <remarks>
    /// The one migration of M5 (m5-schema; docs/data-model.md "M5Calls göçü"). Additions only. New tables:
    /// <c>web_push_subscriptions</c> (T15 b) and <c>cluster_secrets</c> (a media node's API secret, the web push key pair,
    /// protected by the key ring). New nullable, default-free columns on <c>calls</c> and <c>call_participants</c>: both
    /// tables exist since the first migration and no code before M5 writes them, so adding the columns and the indexes
    /// touches no row and takes no long lock. Of the other tables only <c>sessions</c> is named (the subscriptions'
    /// foreign key points at it; its schema does not change). No table of the message hot path is named. Down drops the
    /// new tables, columns and indexes (M4 code reads none of them).
    /// </remarks>
    public partial class M5Calls : Migration
    {
        /// <summary>The migration id.</summary>
        public const string Id = "20261214074722_M5Calls";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte[]>(
                name: "card_message_id",
                table: "calls",
                type: "binary(16)",
                fixedLength: true,
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "link_secret",
                table: "calls",
                type: "binary(32)",
                fixedLength: true,
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "media_node",
                table: "calls",
                type: "varchar(32)",
                unicode: false,
                maxLength: 32,
                nullable: true,
                collation: "Latin1_General_100_BIN2");

            migrationBuilder.AddColumn<string>(
                name: "media_room_id",
                table: "calls",
                type: "varchar(64)",
                unicode: false,
                maxLength: 64,
                nullable: true,
                collation: "Latin1_General_100_BIN2");

            migrationBuilder.AddColumn<byte>(
                name: "outcome",
                table: "calls",
                type: "tinyint",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ring_deadline",
                table: "calls",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "start_request_id",
                table: "calls",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "title",
                table: "calls",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "version",
                table: "calls",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "webinar",
                table: "calls",
                type: "bit",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "media_session_id",
                table: "call_participants",
                type: "varchar(64)",
                unicode: false,
                maxLength: 64,
                nullable: true,
                collation: "Latin1_General_100_BIN2");

            migrationBuilder.AddColumn<DateTime>(
                name: "removed_at",
                table: "call_participants",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "removed_by",
                table: "call_participants",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<byte>(
                name: "role",
                table: "call_participants",
                type: "tinyint",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "seat_request_id",
                table: "call_participants",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "seat_session_id",
                table: "call_participants",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "cluster_secrets",
                columns: table => new
                {
                    name = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    public_part = table.Column<string>(type: "varchar(256)", unicode: false, maxLength: 256, nullable: true),
                    protected_value = table.Column<string>(type: "varchar(max)", unicode: false, nullable: false),
                    updated_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_cluster_secrets", x => x.name)
                        .Annotation("SqlServer:Clustered", true);
                });

            migrationBuilder.CreateTable(
                name: "web_push_subscriptions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    user_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    session_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    endpoint = table.Column<string>(type: "varchar(2048)", unicode: false, maxLength: 2048, nullable: false, collation: "Latin1_General_100_BIN2"),
                    endpoint_hash = table.Column<byte[]>(type: "binary(32)", nullable: false, computedColumnSql: "CONVERT(binary(32), HASHBYTES('SHA2_256', [endpoint]))", stored: true),
                    p256dh = table.Column<byte[]>(type: "binary(65)", fixedLength: true, maxLength: 65, nullable: false),
                    auth = table.Column<byte[]>(type: "binary(16)", fixedLength: true, maxLength: 16, nullable: false),
                    registered_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_web_push_subscriptions", x => x.id)
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_web_push_subscriptions_sessions_session_id",
                        column: x => x.session_id,
                        principalTable: "sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_calls_live_node",
                table: "calls",
                column: "media_node",
                filter: "[state] < 2 AND [media_node] IS NOT NULL")
                .Annotation("SqlServer:Include", new[] { "media_room_id", "version" });

            migrationBuilder.CreateIndex(
                name: "IX_calls_ringing",
                table: "calls",
                column: "ring_deadline",
                filter: "[state] < 2 AND [ring_deadline] IS NOT NULL")
                .Annotation("SqlServer:Include", new[] { "version" });

            migrationBuilder.CreateIndex(
                name: "IX_calls_uncarded",
                table: "calls",
                column: "ended_at",
                filter: "[state] = 2 AND [card_message_id] IS NULL AND [conversation_id] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_calls_live_conversation",
                table: "calls",
                column: "conversation_id",
                unique: true,
                filter: "[conversation_id] IS NOT NULL AND [state] < 2")
                .Annotation("SqlServer:Include", new[] { "kind", "state", "version", "started_by", "started_at", "ring_deadline", "webinar" });

            migrationBuilder.CreateIndex(
                name: "UX_calls_start_request",
                table: "calls",
                columns: new[] { "started_by", "start_request_id" },
                unique: true,
                filter: "[start_request_id] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_call_participants_live_user",
                table: "call_participants",
                column: "user_id",
                filter: "[state] IN (1, 2)")
                .Annotation("SqlServer:Include", new[] { "state", "role", "seat_request_id" });

            migrationBuilder.CreateIndex(
                name: "IX_web_push_subscriptions_endpoint_hash",
                table: "web_push_subscriptions",
                column: "endpoint_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_web_push_subscriptions_session_id",
                table: "web_push_subscriptions",
                column: "session_id");

            migrationBuilder.CreateIndex(
                name: "IX_web_push_subscriptions_user_id",
                table: "web_push_subscriptions",
                column: "user_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "cluster_secrets");

            migrationBuilder.DropTable(
                name: "web_push_subscriptions");

            migrationBuilder.DropIndex(
                name: "IX_calls_live_node",
                table: "calls");

            migrationBuilder.DropIndex(
                name: "IX_calls_ringing",
                table: "calls");

            migrationBuilder.DropIndex(
                name: "IX_calls_uncarded",
                table: "calls");

            migrationBuilder.DropIndex(
                name: "UX_calls_live_conversation",
                table: "calls");

            migrationBuilder.DropIndex(
                name: "UX_calls_start_request",
                table: "calls");

            migrationBuilder.DropIndex(
                name: "IX_call_participants_live_user",
                table: "call_participants");

            migrationBuilder.DropColumn(
                name: "card_message_id",
                table: "calls");

            migrationBuilder.DropColumn(
                name: "link_secret",
                table: "calls");

            migrationBuilder.DropColumn(
                name: "media_node",
                table: "calls");

            migrationBuilder.DropColumn(
                name: "media_room_id",
                table: "calls");

            migrationBuilder.DropColumn(
                name: "outcome",
                table: "calls");

            migrationBuilder.DropColumn(
                name: "ring_deadline",
                table: "calls");

            migrationBuilder.DropColumn(
                name: "start_request_id",
                table: "calls");

            migrationBuilder.DropColumn(
                name: "title",
                table: "calls");

            migrationBuilder.DropColumn(
                name: "version",
                table: "calls");

            migrationBuilder.DropColumn(
                name: "webinar",
                table: "calls");

            migrationBuilder.DropColumn(
                name: "media_session_id",
                table: "call_participants");

            migrationBuilder.DropColumn(
                name: "removed_at",
                table: "call_participants");

            migrationBuilder.DropColumn(
                name: "removed_by",
                table: "call_participants");

            migrationBuilder.DropColumn(
                name: "role",
                table: "call_participants");

            migrationBuilder.DropColumn(
                name: "seat_request_id",
                table: "call_participants");

            migrationBuilder.DropColumn(
                name: "seat_session_id",
                table: "call_participants");
        }
    }
}
