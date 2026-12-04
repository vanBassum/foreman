using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Foreman.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class WorkersAndRepositories : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Workers could not exist yet: none has a token, and none can be kept.
            migrationBuilder.Sql("""DELETE FROM "Workers";""");

            migrationBuilder.AddColumn<byte[]>(
                name: "TokenHash",
                table: "Workers",
                type: "bytea",
                maxLength: 32,
                nullable: false,
                defaultValue: new byte[0]);

            migrationBuilder.AddColumn<string>(
                name: "AgentSessionId",
                table: "AgentSessions",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "HandledThroughMessageId",
                table: "AgentSessions",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<Guid>(
                name: "WorkerId",
                table: "AgentSessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Repositories",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Url = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Repositories", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Repositories_Projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "WorkerPairings",
                columns: table => new
                {
                    DeviceCodeHash = table.Column<byte[]>(type: "bytea", maxLength: 32, nullable: false),
                    UserCode = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    WorkerName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    WorkerId = table.Column<Guid>(type: "uuid", nullable: true),
                    PendingToken = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Denied = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkerPairings", x => x.DeviceCodeHash);
                    table.ForeignKey(
                        name: "FK_WorkerPairings_Workers_WorkerId",
                        column: x => x.WorkerId,
                        principalTable: "Workers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Workers_TokenHash",
                table: "Workers",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentSessions_Status",
                table: "AgentSessions",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_AgentSessions_WorkerId",
                table: "AgentSessions",
                column: "WorkerId");

            migrationBuilder.CreateIndex(
                name: "IX_Repositories_ProjectId",
                table: "Repositories",
                column: "ProjectId");

            migrationBuilder.CreateIndex(
                name: "IX_WorkerPairings_UserCode",
                table: "WorkerPairings",
                column: "UserCode",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WorkerPairings_WorkerId",
                table: "WorkerPairings",
                column: "WorkerId");

            migrationBuilder.AddForeignKey(
                name: "FK_AgentSessions_Workers_WorkerId",
                table: "AgentSessions",
                column: "WorkerId",
                principalTable: "Workers",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            // A project's one repository URL becomes its first repository.
            migrationBuilder.Sql("""
                INSERT INTO "Repositories" ("Id", "ProjectId", "Name", "Url", "CreatedAt")
                SELECT gen_random_uuid(), p."Id",
                       COALESCE(NULLIF(regexp_replace(regexp_replace(p."RepositoryUrl", '(\.git)?/*$', ''), '^.*[/:\\]', ''), ''), 'repository'),
                       p."RepositoryUrl", p."CreatedAt"
                FROM "Projects" p
                WHERE p."RepositoryUrl" IS NOT NULL AND p."RepositoryUrl" <> '';
                """);

            migrationBuilder.DropColumn(
                name: "RepositoryUrl",
                table: "Projects");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AgentSessions_Workers_WorkerId",
                table: "AgentSessions");

            migrationBuilder.DropTable(
                name: "Repositories");

            migrationBuilder.DropTable(
                name: "WorkerPairings");

            migrationBuilder.DropIndex(
                name: "IX_Workers_TokenHash",
                table: "Workers");

            migrationBuilder.DropIndex(
                name: "IX_AgentSessions_Status",
                table: "AgentSessions");

            migrationBuilder.DropIndex(
                name: "IX_AgentSessions_WorkerId",
                table: "AgentSessions");

            migrationBuilder.DropColumn(
                name: "TokenHash",
                table: "Workers");

            migrationBuilder.DropColumn(
                name: "AgentSessionId",
                table: "AgentSessions");

            migrationBuilder.DropColumn(
                name: "HandledThroughMessageId",
                table: "AgentSessions");

            migrationBuilder.DropColumn(
                name: "WorkerId",
                table: "AgentSessions");

            migrationBuilder.AddColumn<string>(
                name: "RepositoryUrl",
                table: "Projects",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);
        }
    }
}
