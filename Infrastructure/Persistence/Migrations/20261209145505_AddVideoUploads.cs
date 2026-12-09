using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddVideoUploads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ImageOnlyRank",
                table: "RankingSnapshotEntries",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MediaType",
                table: "Images",
                type: "text",
                nullable: false,
                defaultValue: "Image");

            migrationBuilder.AddColumn<string>(
                name: "PosterKey",
                table: "Images",
                type: "character varying(260)",
                maxLength: 260,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IncludeVideos",
                table: "ForMeFeeds",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Images_VideoAssets",
                table: "Images",
                sql: " \"MediaType\" = 'Image' OR (\"MediaType\" = 'Video' AND \"PosterKey\" IS NOT NULL AND \"ContentType\" IN ('video/mp4', 'video/webm')) ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Images_VideoAssets",
                table: "Images");

            migrationBuilder.DropColumn(
                name: "ImageOnlyRank",
                table: "RankingSnapshotEntries");

            migrationBuilder.DropColumn(
                name: "MediaType",
                table: "Images");

            migrationBuilder.DropColumn(
                name: "PosterKey",
                table: "Images");

            migrationBuilder.DropColumn(
                name: "IncludeVideos",
                table: "ForMeFeeds");
        }
    }
}
