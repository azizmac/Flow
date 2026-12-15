using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Flow.Auth.Migrations
{
    /// <inheritdoc />
    public partial class RequireInvitedEmailConfirmation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "RequiresEmailConfirmation",
                schema: "auth",
                table: "AspNetUsers",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RequiresEmailConfirmation",
                schema: "auth",
                table: "AspNetUsers");
        }
    }
}
