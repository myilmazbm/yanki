using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yanki.Data.Migrations
{
    /// <inheritdoc />
    /// <remarks>
    /// M5 (m5-calls-move-grace, P46; docs/data-model.md "M5CallsMovedAt göçü"): one nullable, default-free column on
    /// <c>calls</c>, the moment the call's placement last changed after its first one. Metadata only: no row is written,
    /// no index is touched, no other table is named. Down drops it (the code before it never reads it).
    /// </remarks>
    public partial class M5CallsMovedAt : Migration
    {
        /// <summary>The migration id.</summary>
        public const string Id = "20261215001617_M5CallsMovedAt";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "media_moved_at",
                table: "calls",
                type: "datetime2(3)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "media_moved_at",
                table: "calls");
        }
    }
}
