using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Flow.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddAiSpecs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ai_artifacts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    BoardId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    ParentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Title = table.Column<string>(type: "text", nullable: false),
                    Markdown = table.Column<string>(type: "text", nullable: false),
                    Sources = table.Column<string>(type: "jsonb", nullable: false),
                    Remarks = table.Column<string>(type: "jsonb", nullable: false),
                    Model = table.Column<string>(type: "text", nullable: false),
                    Template = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ai_artifacts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ai_artifacts_Boards_BoardId",
                        column: x => x.BoardId,
                        principalTable: "Boards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ai_artifacts_Users_ActorId",
                        column: x => x.ActorId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ai_artifacts_ai_artifacts_ParentId",
                        column: x => x.ParentId,
                        principalTable: "ai_artifacts",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "ai_plans",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SpecId = table.Column<Guid>(type: "uuid", nullable: false),
                    Items = table.Column<string>(type: "jsonb", nullable: false),
                    Model = table.Column<string>(type: "text", nullable: false),
                    Template = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ai_plans", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ai_plans_ai_artifacts_SpecId",
                        column: x => x.SpecId,
                        principalTable: "ai_artifacts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ai_plan_applications",
                columns: table => new
                {
                    PlanId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    BoardId = table.Column<Guid>(type: "uuid", nullable: false),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                    SelectionHash = table.Column<string>(type: "text", nullable: false),
                    Result = table.Column<string>(type: "jsonb", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ai_plan_applications", x => x.PlanId);
                    table.ForeignKey(
                        name: "FK_ai_plan_applications_ai_plans_PlanId",
                        column: x => x.PlanId,
                        principalTable: "ai_plans",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ai_artifacts_ActorId",
                table: "ai_artifacts",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_ai_artifacts_BoardId_ActorId_CreatedAt",
                table: "ai_artifacts",
                columns: new[] { "BoardId", "ActorId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ai_artifacts_DocumentId_Version",
                table: "ai_artifacts",
                columns: new[] { "DocumentId", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ai_artifacts_ParentId",
                table: "ai_artifacts",
                column: "ParentId");

            migrationBuilder.CreateIndex(
                name: "IX_ai_plan_applications_BoardId_OperationId",
                table: "ai_plan_applications",
                columns: new[] { "BoardId", "OperationId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ai_plans_SpecId",
                table: "ai_plans",
                column: "SpecId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ai_plan_applications");

            migrationBuilder.DropTable(
                name: "ai_plans");

            migrationBuilder.DropTable(
                name: "ai_artifacts");
        }
    }
}
