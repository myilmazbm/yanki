using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yanki.Data.Migrations
{
    /// <inheritdoc />
    public partial class M1Identity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "is_org_admin_granted",
                table: "users",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "sid",
                table: "users",
                type: "nvarchar(184)",
                maxLength: 184,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "upn",
                table: "users",
                type: "nvarchar(1024)",
                maxLength: 1024,
                nullable: true);

            migrationBuilder.AddColumn<byte>(
                name: "auth_method",
                table: "sessions",
                type: "tinyint",
                nullable: false,
                defaultValue: (byte)0);

            migrationBuilder.CreateIndex(
                name: "IX_users_sid",
                table: "users",
                column: "sid",
                unique: true,
                filter: "[sid] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_sessions_revoked_at",
                table: "sessions",
                column: "revoked_at",
                filter: "[revoked_at] IS NOT NULL");

            // Hand edit (docs/data-model.md "M1Identity göçünde elle eklenen adım"): EF would drop and
            // recreate the index, which loses the PAGE compression every messages index carries.
            // DROP_EXISTING swaps it in one statement and keeps the compression.
            migrationBuilder.Sql(
                "CREATE INDEX [IX_messages_parent_id_seq] ON [messages] ([parent_id], [seq]) " +
                "WHERE [parent_id] IS NOT NULL " +
                "WITH (DROP_EXISTING = ON, DATA_COMPRESSION = PAGE);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_users_sid",
                table: "users");

            migrationBuilder.DropIndex(
                name: "IX_sessions_revoked_at",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "is_org_admin_granted",
                table: "users");

            migrationBuilder.DropColumn(
                name: "sid",
                table: "users");

            migrationBuilder.DropColumn(
                name: "upn",
                table: "users");

            migrationBuilder.DropColumn(
                name: "auth_method",
                table: "sessions");

            // Hand edit, the mirror of Up: restores the Init definition, compression included.
            migrationBuilder.Sql(
                "CREATE INDEX [IX_messages_parent_id_seq] ON [messages] ([parent_id], [seq]) " +
                "INCLUDE ([conversation_id]) " +
                "WHERE [parent_id] IS NOT NULL " +
                "WITH (DROP_EXISTING = ON, DATA_COMPRESSION = PAGE);");
        }
    }
}
