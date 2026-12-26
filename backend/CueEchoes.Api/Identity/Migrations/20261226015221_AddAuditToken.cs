using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CueEchoes.Api.Identity.Migrations
{
    /// <inheritdoc />
    public partial class AddAuditToken : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Token",
                table: "AuditEntries",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Token",
                table: "AuditEntries");
        }
    }
}
