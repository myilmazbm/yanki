using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yanki.Data.Migrations
{
    /// <inheritdoc />
    /// <remarks>
    /// Hand-written, no model change (docs/data-model.md "İstatistikler"). SQL Server's default updates a statistic
    /// synchronously: the first statement compiled after the statistic crossed its modification threshold scans the
    /// table and every statement that needs it waits. On messages (one row per send) that threshold is crossed every
    /// sqrt(1000 x rows) inserts, about every five minutes at 700 sends/s on 50M rows, and the wait was 1.4-2.1 s:
    /// sends stalled up to 0.6 s, and a sequencer gap fill that compiled at that moment held its conversation's
    /// delivery for the whole update (docs/m2-measurements.md "Madde 4'ten önce"). With the asynchronous option the
    /// statement compiles with the statistic it has and the update runs as a background job; waiting at low priority
    /// keeps that job's final schema lock from blocking the statements that compile meanwhile.
    /// </remarks>
    public partial class M2AsyncStatistics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ALTER DATABASE cannot run inside the migration transaction.
            migrationBuilder.Sql(
                "ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS_ASYNC ON;",
                suppressTransaction: true);

            // SQL Server 2022 (16) and later; an older server keeps the default (the swap may then briefly block).
            migrationBuilder.Sql(
                """
                IF CONVERT(int, SERVERPROPERTY('ProductMajorVersion')) >= 16
                    EXEC (N'ALTER DATABASE SCOPED CONFIGURATION SET ASYNC_STATS_UPDATE_WAIT_AT_LOW_PRIORITY = ON;');
                """,
                suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                IF CONVERT(int, SERVERPROPERTY('ProductMajorVersion')) >= 16
                    EXEC (N'ALTER DATABASE SCOPED CONFIGURATION SET ASYNC_STATS_UPDATE_WAIT_AT_LOW_PRIORITY = OFF;');
                """,
                suppressTransaction: true);
            migrationBuilder.Sql(
                "ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS_ASYNC OFF;",
                suppressTransaction: true);
        }
    }
}
