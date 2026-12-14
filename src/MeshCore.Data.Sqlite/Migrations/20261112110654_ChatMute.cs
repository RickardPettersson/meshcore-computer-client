using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeshCore.Data.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class ChatMute : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsMuted",
                table: "ReadMarkers",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsMuted",
                table: "ReadMarkers");
        }
    }
}
