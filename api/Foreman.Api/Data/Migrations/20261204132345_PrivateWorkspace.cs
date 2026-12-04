using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Foreman.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class PrivateWorkspace : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "OwnerUserId",
                table: "Workers",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<Guid>(
                name: "OwnerUserId",
                table: "Projects",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.CreateIndex(
                name: "IX_Workers_OwnerUserId",
                table: "Workers",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_Projects_OwnerUserId",
                table: "Projects",
                column: "OwnerUserId");

            // Projects from before they were private go to whoever started a
            // session in them first, else to the first user. Workers had no way
            // to exist yet; any that do have no known owner and go.
            migrationBuilder.Sql("""
                UPDATE "Projects" p SET "OwnerUserId" = COALESCE(
                    (SELECT s."StartedByUserId" FROM "AgentSessions" s
                     WHERE s."ProjectId" = p."Id" ORDER BY s."CreatedAt" LIMIT 1),
                    (SELECT u."Id" FROM "Users" u ORDER BY u."CreatedAt" LIMIT 1),
                    p."OwnerUserId");
                DELETE FROM "Projects" WHERE "OwnerUserId" NOT IN (SELECT "Id" FROM "Users");
                DELETE FROM "Workers";
                """);

            migrationBuilder.AddForeignKey(
                name: "FK_Projects_Users_OwnerUserId",
                table: "Projects",
                column: "OwnerUserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Workers_Users_OwnerUserId",
                table: "Workers",
                column: "OwnerUserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Projects_Users_OwnerUserId",
                table: "Projects");

            migrationBuilder.DropForeignKey(
                name: "FK_Workers_Users_OwnerUserId",
                table: "Workers");

            migrationBuilder.DropIndex(
                name: "IX_Workers_OwnerUserId",
                table: "Workers");

            migrationBuilder.DropIndex(
                name: "IX_Projects_OwnerUserId",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "OwnerUserId",
                table: "Workers");

            migrationBuilder.DropColumn(
                name: "OwnerUserId",
                table: "Projects");
        }
    }
}
