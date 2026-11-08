using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MediaMan.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDownloadLibraryId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "LibraryId",
                table: "Downloads",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Downloads_LibraryId",
                table: "Downloads",
                column: "LibraryId");

            migrationBuilder.AddForeignKey(
                name: "FK_Downloads_Libraries_LibraryId",
                table: "Downloads",
                column: "LibraryId",
                principalTable: "Libraries",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Downloads_Libraries_LibraryId",
                table: "Downloads");

            migrationBuilder.DropIndex(
                name: "IX_Downloads_LibraryId",
                table: "Downloads");

            migrationBuilder.DropColumn(
                name: "LibraryId",
                table: "Downloads");
        }
    }
}
