using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Optimisarr.Data.Migrations
{
    /// <inheritdoc />
    public partial class SaveSubtitlesAsFiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SubtitleFilesJson",
                table: "Replacements",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SubtitleCodecs",
                table: "MediaFiles",
                type: "TEXT",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RemoveSavedSubtitles",
                table: "Libraries",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "SaveSubtitleFiles",
                table: "Libraries",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "SaveSubtitleLanguages",
                table: "Libraries",
                type: "TEXT",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SubtitleFilePlanJson",
                table: "Jobs",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SubtitleFilesJson",
                table: "Replacements");

            migrationBuilder.DropColumn(
                name: "SubtitleCodecs",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "RemoveSavedSubtitles",
                table: "Libraries");

            migrationBuilder.DropColumn(
                name: "SaveSubtitleFiles",
                table: "Libraries");

            migrationBuilder.DropColumn(
                name: "SaveSubtitleLanguages",
                table: "Libraries");

            migrationBuilder.DropColumn(
                name: "SubtitleFilePlanJson",
                table: "Jobs");
        }
    }
}
