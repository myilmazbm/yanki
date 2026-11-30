using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yanki.Data.Migrations
{
    /// <inheritdoc />
    /// <remarks>
    /// Additive (plan T16, docs/data-model.md "M3Messaging göçü"): every column added to an existing table is nullable
    /// with no default, and no index on messages or conversation_members is added or rebuilt, so on messages and
    /// conversations the migration is a metadata-only change at any size. Hand edit: reactions.emoji gets a binary
    /// collation through drop key, drop the column's non-index statistics, alter, add key (SQL Server cannot alter the
    /// collation of a key column or of a column statistics depend on, and EF's AlterColumn does not drop the key); Down first deletes the reaction rows that would collide under the old
    /// collation (rows that differ only in emoji), keeping the oldest of each group.
    /// </remarks>
    public partial class M3Messaging : Migration
    {
        /// <summary>The migration id.</summary>
        public const string Id = "20261130170356_M3Messaging";

        private static void SetEmojiCollation(MigrationBuilder migrationBuilder, string collation)
        {
            migrationBuilder.Sql("ALTER TABLE [reactions] DROP CONSTRAINT [PK_reactions];");

            // Column statistics that belong to no index (auto-created _WA_Sys ones, or ones a DBA created) also block a
            // collation change; dropping the key removes only its own. SQL Server recreates them on demand.
            migrationBuilder.Sql(
                """
                DECLARE @drop nvarchar(max) = (
                    SELECT STRING_AGG(CONVERT(nvarchar(max), N'DROP STATISTICS [reactions].' + QUOTENAME(s.name) + N';'), N' ')
                    FROM sys.stats AS s
                    JOIN sys.stats_columns AS sc ON sc.object_id = s.object_id AND sc.stats_id = s.stats_id
                    JOIN sys.columns AS c ON c.object_id = sc.object_id AND c.column_id = sc.column_id
                    WHERE s.object_id = OBJECT_ID(N'[reactions]') AND c.name = N'emoji'
                      AND NOT EXISTS (SELECT 1 FROM sys.indexes AS i WHERE i.object_id = s.object_id AND i.index_id = s.stats_id));
                IF @drop IS NOT NULL EXEC sys.sp_executesql @drop;
                """);
            migrationBuilder.Sql($"ALTER TABLE [reactions] ALTER COLUMN [emoji] nvarchar(32) COLLATE {collation} NOT NULL;");
            migrationBuilder.Sql(
                "ALTER TABLE [reactions] ADD CONSTRAINT [PK_reactions] PRIMARY KEY CLUSTERED ([message_id], [user_id], [emoji]);");
        }

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "general_conversation_id",
                table: "teams",
                type: "uniqueidentifier",
                nullable: true);

            // Hand edit: replaces EF's AlterColumn (collation of a key column).
            SetEmojiCollation(migrationBuilder, "Latin1_General_100_BIN2");

            migrationBuilder.AddColumn<Guid>(
                name: "deleted_by",
                table: "messages",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "mentions",
                table: "messages",
                type: "varbinary(321)",
                maxLength: 321,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "reaction_summary",
                table: "messages",
                type: "varchar(2000)",
                unicode: false,
                maxLength: 2000,
                nullable: true,
                collation: "Latin1_General_100_BIN2_UTF8");

            migrationBuilder.AddColumn<long>(
                name: "last_everyone_mention_seq",
                table: "conversations",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "member_count",
                table: "conversations",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<byte>(
                name: "visibility",
                table: "conversations",
                type: "tinyint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "loss_audits",
                columns: table => new
                {
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    session_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    user_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    platform = table.Column<byte>(type: "tinyint", nullable: false),
                    app_version = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    first_seen_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    requests = table.Column<int>(type: "int", nullable: false),
                    audits_completed = table.Column<int>(type: "int", nullable: false),
                    last_completed_at = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    conversations_checked = table.Column<int>(type: "int", nullable: false),
                    mismatches = table.Column<int>(type: "int", nullable: false),
                    failed_operations = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_loss_audits", x => new { x.day, x.session_id })
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("ck_loss_audits_counters", "[requests] >= 0 AND [audits_completed] >= 0 AND [conversations_checked] >= 0 AND [mismatches] >= 0 AND [failed_operations] >= 0");
                });

            migrationBuilder.CreateTable(
                name: "message_changes",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    conversation_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    seq = table.Column<long>(type: "bigint", nullable: false),
                    message_id = table.Column<byte[]>(type: "binary(16)", fixedLength: true, nullable: false),
                    rev = table.Column<long>(type: "bigint", nullable: false),
                    kind = table.Column<byte>(type: "tinyint", nullable: false),
                    changed_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_message_changes", x => x.id)
                        .Annotation("SqlServer:Clustered", true);
                });

            migrationBuilder.CreateTable(
                name: "search_nodes",
                columns: table => new
                {
                    node_id = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ready = table.Column<bool>(type: "bit", nullable: false),
                    document_count = table.Column<long>(type: "bigint", nullable: false),
                    message_cursor = table.Column<byte[]>(type: "binary(16)", fixedLength: true, nullable: true),
                    change_cursor = table.Column<long>(type: "bigint", nullable: true),
                    feed_lag_ms = table.Column<int>(type: "int", nullable: true),
                    index_bytes = table.Column<long>(type: "bigint", nullable: true),
                    rebuild_started_at = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    rebuild_completed_at = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    rebuild_document_count = table.Column<long>(type: "bigint", nullable: true),
                    updated_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_search_nodes", x => x.node_id)
                        .Annotation("SqlServer:Clustered", true);
                    table.CheckConstraint("ck_search_nodes_counts", "[document_count] >= 0");
                });

            migrationBuilder.CreateIndex(
                name: "IX_teams_general_conversation_id",
                table: "teams",
                column: "general_conversation_id",
                unique: true,
                filter: "[general_conversation_id] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_loss_audits_user_id_day",
                table: "loss_audits",
                columns: new[] { "user_id", "day" })
                .Annotation("SqlServer:Include", new[] { "requests" });

            migrationBuilder.AddForeignKey(
                name: "FK_teams_conversations_general_conversation_id",
                table: "teams",
                column: "general_conversation_id",
                principalTable: "conversations",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_teams_conversations_general_conversation_id",
                table: "teams");

            migrationBuilder.DropTable(
                name: "loss_audits");

            migrationBuilder.DropTable(
                name: "message_changes");

            migrationBuilder.DropTable(
                name: "search_nodes");

            migrationBuilder.DropIndex(
                name: "IX_teams_general_conversation_id",
                table: "teams");

            migrationBuilder.DropColumn(
                name: "general_conversation_id",
                table: "teams");

            migrationBuilder.DropColumn(
                name: "deleted_by",
                table: "messages");

            migrationBuilder.DropColumn(
                name: "mentions",
                table: "messages");

            migrationBuilder.DropColumn(
                name: "reaction_summary",
                table: "messages");

            migrationBuilder.DropColumn(
                name: "last_everyone_mention_seq",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "member_count",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "visibility",
                table: "conversations");

            // Hand edit: back to the database default collation. Rows that differ only in emoji compare equal there and
            // would break the key: keep the oldest of each such group (M2 has no reaction feature to lose).
            migrationBuilder.Sql(
                """
                WITH ranked AS (
                    SELECT ROW_NUMBER() OVER (
                        PARTITION BY [message_id], [user_id], [emoji] COLLATE DATABASE_DEFAULT
                        ORDER BY [created_at], [emoji]) AS [n]
                    FROM [reactions])
                DELETE FROM ranked WHERE [n] > 1;
                """);
            SetEmojiCollation(migrationBuilder, "DATABASE_DEFAULT");
        }
    }
}
