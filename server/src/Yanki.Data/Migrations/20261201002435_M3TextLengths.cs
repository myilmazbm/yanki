using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yanki.Data.Migrations
{
    /// <inheritdoc />
    /// <remarks>
    /// P20 (at): <c>teams.description</c> and <c>conversations.topic</c> hold what the protocol allows, 1,000 code points,
    /// which is up to 2,000 UTF-16 units. A length increase of a variable-length column only: a metadata change in SQL
    /// Server that rewrites no row and moves no data; no index includes either column. Every other text column of teams
    /// and channels already holds its protocol limit (<c>teams.name</c> 256 units for 100 code points, <c>title</c>
    /// 2,000 units for the group title limit of at most 1,000 code points, <c>teams.slug</c> 64 for a canonical id).
    /// Down narrows the columns again and fails if a longer text was stored meanwhile.
    /// </remarks>
    public partial class M3TextLengths : Migration
    {
        /// <summary>This migration's id.</summary>
        public const string Id = "20261201002435_M3TextLengths";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "description",
                table: "teams",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(1024)",
                oldMaxLength: 1024,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "topic",
                table: "conversations",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(1024)",
                oldMaxLength: 1024,
                oldNullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "description",
                table: "teams",
                type: "nvarchar(1024)",
                maxLength: 1024,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(2000)",
                oldMaxLength: 2000,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "topic",
                table: "conversations",
                type: "nvarchar(1024)",
                maxLength: 1024,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(2000)",
                oldMaxLength: 2000,
                oldNullable: true);
        }
    }
}
