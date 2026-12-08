using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Foreman.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class RunnerAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Before this, a lent worker served everyone in the project: existing
            // shares keep exactly that, no more and no less.
            migrationBuilder.AddColumn<bool>(
                name: "AllMembers",
                table: "ProjectWorkers",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.CreateTable(
                name: "ProjectWorkerUsers",
                columns: table => new
                {
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkerId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    AddedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProjectWorkerUsers", x => new { x.ProjectId, x.WorkerId, x.UserId });
                    table.ForeignKey(
                        name: "FK_ProjectWorkerUsers_ProjectWorkers_ProjectId_WorkerId",
                        columns: x => new { x.ProjectId, x.WorkerId },
                        principalTable: "ProjectWorkers",
                        principalColumns: new[] { "ProjectId", "WorkerId" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ProjectWorkerUsers_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProjectWorkerUsers_UserId",
                table: "ProjectWorkerUsers",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProjectWorkerUsers");

            migrationBuilder.DropColumn(
                name: "AllMembers",
                table: "ProjectWorkers");
        }
    }
}
