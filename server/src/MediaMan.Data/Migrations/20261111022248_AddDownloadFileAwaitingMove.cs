using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MediaMan.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDownloadFileAwaitingMove : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AwaitingMove",
                table: "DownloadFiles",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            // Keep pending moves from before the flag: the move pass clears it on files already in place.
            migrationBuilder.Sql("UPDATE DownloadFiles SET AwaitingMove = 1 WHERE ImportPath IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AwaitingMove",
                table: "DownloadFiles");
        }
    }
}
