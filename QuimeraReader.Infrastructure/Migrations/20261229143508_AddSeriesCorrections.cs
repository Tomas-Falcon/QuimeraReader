using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QuimeraReader.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSeriesCorrections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Aliases",
                table: "Series",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CoverBookId",
                table: "Series",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EditionGroup",
                table: "Books",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "GroupedInVolume",
                table: "Books",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SeriesEditedByUser",
                table: "Books",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_Books_EditionGroup",
                table: "Books",
                column: "EditionGroup");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Books_EditionGroup",
                table: "Books");

            migrationBuilder.DropColumn(
                name: "Aliases",
                table: "Series");

            migrationBuilder.DropColumn(
                name: "CoverBookId",
                table: "Series");

            migrationBuilder.DropColumn(
                name: "EditionGroup",
                table: "Books");

            migrationBuilder.DropColumn(
                name: "GroupedInVolume",
                table: "Books");

            migrationBuilder.DropColumn(
                name: "SeriesEditedByUser",
                table: "Books");
        }
    }
}
