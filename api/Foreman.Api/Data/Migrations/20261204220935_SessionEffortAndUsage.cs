using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Foreman.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class SessionEffortAndUsage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Effort",
                table: "AgentSessions",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PeakContextTokens",
                table: "AgentSessions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "UsageCacheReadTokens",
                table: "AgentSessions",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<long>(
                name: "UsageCacheWriteTokens",
                table: "AgentSessions",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<int>(
                name: "UsageCalls",
                table: "AgentSessions",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "UsageInputTokens",
                table: "AgentSessions",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<long>(
                name: "UsageOutputTokens",
                table: "AgentSessions",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            // Sessions started since model choice came in got the defaults of then written out
            // (Claude Opus 5.5, 400k). Nobody chose those: let them follow the defaults, as all others do.
            migrationBuilder.Sql("""UPDATE "AgentSessions" SET "Model" = NULL WHERE "Model" = 'claude-opus-5-5'""");
            migrationBuilder.Sql("""UPDATE "AgentSessions" SET "ContextLimit" = NULL WHERE "ContextLimit" = 400000""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Effort",
                table: "AgentSessions");

            migrationBuilder.DropColumn(
                name: "PeakContextTokens",
                table: "AgentSessions");

            migrationBuilder.DropColumn(
                name: "UsageCacheReadTokens",
                table: "AgentSessions");

            migrationBuilder.DropColumn(
                name: "UsageCacheWriteTokens",
                table: "AgentSessions");

            migrationBuilder.DropColumn(
                name: "UsageCalls",
                table: "AgentSessions");

            migrationBuilder.DropColumn(
                name: "UsageInputTokens",
                table: "AgentSessions");

            migrationBuilder.DropColumn(
                name: "UsageOutputTokens",
                table: "AgentSessions");
        }
    }
}
