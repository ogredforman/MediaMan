using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MediaMan.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTrackPreferences : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TrackPreferences",
                columns: table => new
                {
                    ProfileId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TitleId = table.Column<Guid>(type: "TEXT", nullable: false),
                    AudioChosen = table.Column<bool>(type: "INTEGER", nullable: false),
                    AudioLanguage = table.Column<string>(type: "TEXT", nullable: true),
                    AudioTitle = table.Column<string>(type: "TEXT", nullable: true),
                    AudioForced = table.Column<bool>(type: "INTEGER", nullable: false),
                    AudioExternal = table.Column<bool>(type: "INTEGER", nullable: false),
                    SubtitleChoice = table.Column<string>(type: "TEXT", nullable: false),
                    SubtitleLanguage = table.Column<string>(type: "TEXT", nullable: true),
                    SubtitleTitle = table.Column<string>(type: "TEXT", nullable: true),
                    SubtitleForced = table.Column<bool>(type: "INTEGER", nullable: false),
                    SubtitleExternal = table.Column<bool>(type: "INTEGER", nullable: false),
                    UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TrackPreferences", x => new { x.ProfileId, x.TitleId });
                    table.ForeignKey(
                        name: "FK_TrackPreferences_Profiles_ProfileId",
                        column: x => x.ProfileId,
                        principalTable: "Profiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_TrackPreferences_Titles_TitleId",
                        column: x => x.TitleId,
                        principalTable: "Titles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TrackPreferences_TitleId",
                table: "TrackPreferences",
                column: "TitleId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TrackPreferences");
        }
    }
}
