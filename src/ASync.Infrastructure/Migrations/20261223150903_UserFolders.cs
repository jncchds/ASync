using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ASync.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class UserFolders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "UserFolders",
                table: "StorageBackends",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "UserId");

            migrationBuilder.AddColumn<string>(
                name: "StorageArea",
                table: "PurgeJobs",
                type: "character varying(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "StorageArea",
                table: "Folders",
                type: "character varying(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "UserAreas",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    StorageBackendId = table.Column<int>(type: "integer", nullable: false),
                    UserId = table.Column<int>(type: "integer", nullable: false),
                    Path = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserAreas", x => x.Id);
                    table.ForeignKey(
                        name: "FK_UserAreas_StorageBackends_StorageBackendId",
                        column: x => x.StorageBackendId,
                        principalTable: "StorageBackends",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_UserAreas_StorageBackendId_Path",
                table: "UserAreas",
                columns: new[] { "StorageBackendId", "Path" },
                unique: true);

            // Everything there is stays where it is: each user of a shared back-end has users/<id> (and the back-ends keep that setting).
            migrationBuilder.Sql("""
                UPDATE "Folders" f SET "StorageArea" = 'users/' || f."UserId" FROM "StorageBackends" b WHERE b."Id" = f."StorageBackendId" AND b."UserId" IS NULL;
                UPDATE "PurgeJobs" SET "StorageArea" = 'users/' || "OwnerUserId" WHERE "SharedStorage";
                INSERT INTO "UserAreas" ("StorageBackendId", "UserId", "Path")
                SELECT DISTINCT "StorageBackendId", "UserId", "StorageArea" FROM "Folders" WHERE "StorageArea" <> '';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "UserAreas");

            migrationBuilder.DropColumn(
                name: "UserFolders",
                table: "StorageBackends");

            migrationBuilder.DropColumn(
                name: "StorageArea",
                table: "PurgeJobs");

            migrationBuilder.DropColumn(
                name: "StorageArea",
                table: "Folders");
        }
    }
}
