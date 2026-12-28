using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CueEchoes.Api.Identity.Migrations
{
    /// <inheritdoc />
    public partial class AddTopicCatalog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Category",
                table: "TopicNotes",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Environment",
                table: "TopicNotes",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Importance",
                table: "TopicNotes",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Publishers",
                table: "TopicNotes",
                type: "TEXT",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.AddColumn<string>(
                name: "ServiceName",
                table: "TopicNotes",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Subscribers",
                table: "TopicNotes",
                type: "TEXT",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.AddColumn<string>(
                name: "Tags",
                table: "TopicNotes",
                type: "TEXT",
                nullable: false,
                defaultValue: "[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Category",
                table: "TopicNotes");

            migrationBuilder.DropColumn(
                name: "Environment",
                table: "TopicNotes");

            migrationBuilder.DropColumn(
                name: "Importance",
                table: "TopicNotes");

            migrationBuilder.DropColumn(
                name: "Publishers",
                table: "TopicNotes");

            migrationBuilder.DropColumn(
                name: "ServiceName",
                table: "TopicNotes");

            migrationBuilder.DropColumn(
                name: "Subscribers",
                table: "TopicNotes");

            migrationBuilder.DropColumn(
                name: "Tags",
                table: "TopicNotes");
        }
    }
}
