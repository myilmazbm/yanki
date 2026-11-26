using System;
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

            migrationBuilder.CreateTable(
                name: "data_protection_keys",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    friendly_name = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    xml = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    created_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_data_protection_keys", x => x.id)
                        .Annotation("SqlServer:Clustered", true);
                });

            migrationBuilder.CreateTable(
                name: "sign_in_handoffs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    code_hash = table.Column<string>(type: "nvarchar(88)", maxLength: 88, nullable: false),
                    user_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    auth_method = table.Column<byte>(type: "tinyint", nullable: false),
                    client_binding = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    created_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    expires_at = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    consumed_at = table.Column<DateTime>(type: "datetime2(3)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sign_in_handoffs", x => x.id)
                        .Annotation("SqlServer:Clustered", true);
                    table.ForeignKey(
                        name: "FK_sign_in_handoffs_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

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

            migrationBuilder.CreateIndex(
                name: "IX_sign_in_handoffs_code_hash",
                table: "sign_in_handoffs",
                column: "code_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_sign_in_handoffs_expires_at",
                table: "sign_in_handoffs",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "IX_sign_in_handoffs_user_id",
                table: "sign_in_handoffs",
                column: "user_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "data_protection_keys");

            migrationBuilder.DropTable(
                name: "sign_in_handoffs");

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
