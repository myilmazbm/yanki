using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yanki.Data.Migrations
{
    /// <inheritdoc />
    /// <remarks>
    /// M5 (m5-calls-media-gone, P48; docs/data-model.md "M5CallsMediaGone göçü"): one nullable, default-free column on
    /// <c>call_participants</c>, since when a seat has had no media session. Metadata only: no row is written, no index is
    /// touched, no other table is named. Down drops it (the code before it never reads it).
    /// </remarks>
    public partial class M5CallsMediaGone : Migration
    {
        /// <summary>The migration id.</summary>
        public const string Id = "20261215103000_M5CallsMediaGone";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "media_gone_at",
                table: "call_participants",
                type: "datetime2(3)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "media_gone_at",
                table: "call_participants");
        }
    }
}
