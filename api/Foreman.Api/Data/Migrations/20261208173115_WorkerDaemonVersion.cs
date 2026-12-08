using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Foreman.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class WorkerDaemonVersion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DaemonVersion",
                table: "Workers",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DaemonVersion",
                table: "Workers");
        }
    }
}
