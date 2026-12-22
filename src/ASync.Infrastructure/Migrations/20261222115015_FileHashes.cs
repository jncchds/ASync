using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ASync.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class FileHashes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "FilesWithoutHash",
                table: "Folders",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastFileCheckAt",
                table: "Folders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastFileCheckMessage",
                table: "Folders",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "LastFileCheckOk",
                table: "Folders",
                type: "boolean",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "FileHashes",
                columns: table => new
                {
                    FolderId = table.Column<int>(type: "integer", nullable: false),
                    PathKey = table.Column<byte[]>(type: "bytea", nullable: false),
                    Path = table.Column<string>(type: "text", nullable: false),
                    Size = table.Column<long>(type: "bigint", nullable: false),
                    Modified = table.Column<long>(type: "bigint", nullable: true),
                    Sha256 = table.Column<byte[]>(type: "bytea", nullable: false),
                    PartSize = table.Column<int>(type: "integer", nullable: false),
                    RecordedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CheckedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Damaged = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FileHashes", x => new { x.FolderId, x.PathKey });
                    table.ForeignKey(
                        name: "FK_FileHashes_Folders_FolderId",
                        column: x => x.FolderId,
                        principalTable: "Folders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FileHashes");

            migrationBuilder.DropColumn(
                name: "FilesWithoutHash",
                table: "Folders");

            migrationBuilder.DropColumn(
                name: "LastFileCheckAt",
                table: "Folders");

            migrationBuilder.DropColumn(
                name: "LastFileCheckMessage",
                table: "Folders");

            migrationBuilder.DropColumn(
                name: "LastFileCheckOk",
                table: "Folders");
        }
    }
}
