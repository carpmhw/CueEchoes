using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CueEchoes.Api.Identity.Migrations
{
    /// <inheritdoc />
    public partial class AddAuditNotificationOptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "HasIcon",
                table: "AuditEntries",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Markdown",
                table: "AuditEntries",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "HasIcon",
                table: "AuditEntries");

            migrationBuilder.DropColumn(
                name: "Markdown",
                table: "AuditEntries");
        }
    }
}
