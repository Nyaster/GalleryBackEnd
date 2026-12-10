using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddImageFirstImportedAtUtc : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "FirstImportedAtUtc",
                table: "Images",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql("""
                CREATE INDEX "IX_Images_GalleryActivity"
                ON "Images" (COALESCE("FirstImportedAtUtc", "UploadedAtUtc") DESC, "Id" DESC)
                WHERE "DeletedAtUtc" IS NULL AND "Visibility" = 'Gallery' AND "ModerationStatus" = 'Approved';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Images_GalleryActivity",
                table: "Images");

            migrationBuilder.DropColumn(
                name: "FirstImportedAtUtc",
                table: "Images");
        }
    }
}
