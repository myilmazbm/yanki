using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yanki.Data.Migrations
{
    /// <inheritdoc />
    /// <remarks>
    /// Hand edits (docs/data-model.md "M2Chat göçünde elle yazılan adımlar"): the message id columns are converted
    /// with raw SQL (drop dependents, ALTER to binary(16), reorder the bytes into RFC order, recreate dependents),
    /// every messages index keeps PAGE compression, existing rows get members_rev = 1 and visible_from_seq = 1, and
    /// the body narrowing refuses to run over a longer body. The migration rewrites messages, so it is a large-table
    /// migration: MigrateOnStartupHostedService refuses to run it at service start on a populated table.
    /// </remarks>
    public partial class M2Chat : Migration
    {
        /// <summary>The migration id, for the large-table rule of the startup migrator.</summary>
        public const string Id = "20261129071636_M2Chat";

        // SQL Server's binary(16) of a uniqueidentifier is the .NET ToByteArray() layout; this permutation turns it
        // into RFC 9562 byte order and back (it is its own inverse).
        // MessageIdStorage.ToBytes is the same order on the .NET side.
        private static string Swap(string column) =>
            $"SUBSTRING({column}, 4, 1) + SUBSTRING({column}, 3, 1) + SUBSTRING({column}, 2, 1) + SUBSTRING({column}, 1, 1) + " +
            $"SUBSTRING({column}, 6, 1) + SUBSTRING({column}, 5, 1) + SUBSTRING({column}, 8, 1) + SUBSTRING({column}, 7, 1) + " +
            $"SUBSTRING({column}, 9, 8)";

        private static void DropMessageIdDependents(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX [IX_messages_id] ON [messages];");
            migrationBuilder.Sql("DROP INDEX [IX_messages_parent_id_seq] ON [messages];");
            migrationBuilder.Sql("ALTER TABLE [reactions] DROP CONSTRAINT [PK_reactions];");
            migrationBuilder.Sql("ALTER TABLE [thread_meta] DROP CONSTRAINT [PK_thread_meta];");
            migrationBuilder.Sql("DROP INDEX [IX_attachments_message_id] ON [attachments];");
        }

        private static void CreateMessageIdDependents(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "CREATE UNIQUE NONCLUSTERED INDEX [IX_messages_id] ON [messages] ([id]) WITH (DATA_COMPRESSION = PAGE);");
            migrationBuilder.Sql(
                "CREATE INDEX [IX_messages_parent_id_seq] ON [messages] ([parent_id], [seq]) " +
                "WHERE [parent_id] IS NOT NULL WITH (DATA_COMPRESSION = PAGE);");
            migrationBuilder.Sql(
                "ALTER TABLE [reactions] ADD CONSTRAINT [PK_reactions] PRIMARY KEY CLUSTERED ([message_id], [user_id], [emoji]);");
            migrationBuilder.Sql(
                "ALTER TABLE [thread_meta] ADD CONSTRAINT [PK_thread_meta] PRIMARY KEY CLUSTERED ([root_message_id]);");
            migrationBuilder.Sql(
                "CREATE INDEX [IX_attachments_message_id] ON [attachments] ([message_id]) WHERE [message_id] IS NOT NULL;");
        }

        private static readonly (string Table, string Column, bool Nullable)[] MessageIdColumns =
        [
            ("messages", "id", false),
            ("messages", "parent_id", true),
            ("reactions", "message_id", false),
            ("thread_meta", "root_message_id", false),
            ("attachments", "message_id", true),
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // K10: the body becomes nvarchar(4000). A longer body would be truncated; refuse instead, before
            // anything changes (the migration runs in one transaction).
            migrationBuilder.Sql(
                "IF EXISTS (SELECT 1 FROM [messages] WHERE DATALENGTH([body]) > 8000) " +
                "THROW 50000, 'M2Chat: a message body is longer than 4000 UTF-16 units; shorten or remove it before migrating.', 1;");

            migrationBuilder.DropIndex(
                name: "IX_conversation_members_user_id",
                table: "conversation_members");

            migrationBuilder.DropCheckConstraint(
                name: "ck_conversation_members_counters",
                table: "conversation_members");

            // T13: every message id column becomes binary(16) in RFC byte order.
            DropMessageIdDependents(migrationBuilder);
            foreach ((string table, string column, bool nullable) in MessageIdColumns)
            {
                migrationBuilder.Sql(
                    $"ALTER TABLE [{table}] ALTER COLUMN [{column}] binary(16) {(nullable ? "NULL" : "NOT NULL")};");
                migrationBuilder.Sql(
                    $"UPDATE [{table}] SET [{column}] = {Swap($"[{column}]")} WHERE [{column}] IS NOT NULL;");
            }

            CreateMessageIdDependents(migrationBuilder);

            migrationBuilder.AlterColumn<string>(
                name: "body",
                table: "messages",
                type: "nvarchar(4000)",
                maxLength: 4000,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)",
                oldNullable: true);

            // ChatOptions.MaxGroupTitleLength counts code points (at most 1,000): up to 2,000 UTF-16 units.
            migrationBuilder.AlterColumn<string>(
                name: "title",
                table: "conversations",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(256)",
                oldMaxLength: 256,
                oldNullable: true);

            migrationBuilder.AddColumn<long>(
                name: "rev",
                table: "messages",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "create_request_id",
                table: "conversations",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "last_rev",
                table: "conversations",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            // Hand edit: an existing conversation has a member set, so its version is 1 (as at creation).
            migrationBuilder.AddColumn<long>(
                name: "members_rev",
                table: "conversations",
                type: "bigint",
                nullable: false,
                defaultValue: 1L);

            // Hand edit: existing members see the full history (K7: initial members get 1).
            migrationBuilder.AddColumn<long>(
                name: "visible_from_seq",
                table: "conversation_members",
                type: "bigint",
                nullable: false,
                defaultValue: 1L);

            // Hand edit: PAGE compression like every messages index (EF's CreateIndex would leave it uncompressed).
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX [IX_messages_conversation_id_rev] ON [messages] ([conversation_id], [rev]) " +
                "WHERE [rev] IS NOT NULL WITH (DATA_COMPRESSION = PAGE);");

            migrationBuilder.AddCheckConstraint(
                name: "ck_messages_rev",
                table: "messages",
                sql: "[rev] IS NULL OR [rev] > 0");

            migrationBuilder.CreateIndex(
                name: "IX_conversations_created_by_create_request_id",
                table: "conversations",
                columns: new[] { "created_by", "create_request_id" },
                unique: true,
                filter: "[create_request_id] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "ck_conversations_counters",
                table: "conversations",
                sql: "[last_rev] >= 0 AND [members_rev] >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_conversation_members_user_id",
                table: "conversation_members",
                column: "user_id")
                .Annotation("SqlServer:Include", new[] { "last_read_seq", "mention_count", "muted", "notify_level", "role", "visible_from_seq" });

            migrationBuilder.AddCheckConstraint(
                name: "ck_conversation_members_counters",
                table: "conversation_members",
                sql: "[last_read_seq] >= 0 AND [mention_count] >= 0 AND [visible_from_seq] >= 1");

            // The clustered index was rewritten (id, body): rebuild so every row is page (and Unicode) compressed.
            migrationBuilder.Sql("ALTER INDEX ALL ON [messages] REBUILD WITH (DATA_COMPRESSION = PAGE);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_messages_conversation_id_rev",
                table: "messages");

            migrationBuilder.DropCheckConstraint(
                name: "ck_messages_rev",
                table: "messages");

            migrationBuilder.DropIndex(
                name: "IX_conversations_created_by_create_request_id",
                table: "conversations");

            migrationBuilder.DropCheckConstraint(
                name: "ck_conversations_counters",
                table: "conversations");

            migrationBuilder.DropIndex(
                name: "IX_conversation_members_user_id",
                table: "conversation_members");

            migrationBuilder.DropCheckConstraint(
                name: "ck_conversation_members_counters",
                table: "conversation_members");

            migrationBuilder.DropColumn(
                name: "rev",
                table: "messages");

            migrationBuilder.DropColumn(
                name: "create_request_id",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "last_rev",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "members_rev",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "visible_from_seq",
                table: "conversation_members");

            // Back to uniqueidentifier: the same permutation restores the .NET byte layout first.
            DropMessageIdDependents(migrationBuilder);
            foreach ((string table, string column, bool nullable) in MessageIdColumns)
            {
                migrationBuilder.Sql(
                    $"UPDATE [{table}] SET [{column}] = {Swap($"[{column}]")} WHERE [{column}] IS NOT NULL;");
                migrationBuilder.Sql(
                    $"ALTER TABLE [{table}] ALTER COLUMN [{column}] uniqueidentifier {(nullable ? "NULL" : "NOT NULL")};");
            }

            CreateMessageIdDependents(migrationBuilder);

            migrationBuilder.AlterColumn<string>(
                name: "body",
                table: "messages",
                type: "nvarchar(max)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(4000)",
                oldMaxLength: 4000,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "title",
                table: "conversations",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(2000)",
                oldMaxLength: 2000,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_conversation_members_user_id",
                table: "conversation_members",
                column: "user_id")
                .Annotation("SqlServer:Include", new[] { "last_read_seq", "mention_count", "muted", "notify_level" });

            migrationBuilder.AddCheckConstraint(
                name: "ck_conversation_members_counters",
                table: "conversation_members",
                sql: "[last_read_seq] >= 0 AND [mention_count] >= 0");

            migrationBuilder.Sql("ALTER INDEX ALL ON [messages] REBUILD WITH (DATA_COMPRESSION = PAGE);");
        }
    }
}
