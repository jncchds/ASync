using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ASync.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OpenLayout : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Layout",
                table: "Folders",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Repository");

            migrationBuilder.AddColumn<string>(
                name: "PathTemplate",
                table: "Folders",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            // Mirror and two-way folders were already ordinary trees on the storage, unencrypted ("Transport" only meant TLS):
            // they are open-layout folders without encryption. Backup folders stay repositories until they are converted.
            migrationBuilder.Sql("""UPDATE "Folders" SET "Layout" = 'Open', "Encryption" = 'None' WHERE "Mode" <> 'Backup';""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Layout",
                table: "Folders");

            migrationBuilder.DropColumn(
                name: "PathTemplate",
                table: "Folders");
        }
    }
}
