using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeshCore.Data.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class HeardNodes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "HeardNodes",
                columns: table => new
                {
                    PublicKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Type = table.Column<byte>(type: "INTEGER", nullable: false),
                    Flags = table.Column<byte>(type: "INTEGER", nullable: false),
                    OutPathLength = table.Column<byte>(type: "INTEGER", nullable: false),
                    OutPath = table.Column<byte[]>(type: "BLOB", nullable: false),
                    Latitude = table.Column<double>(type: "REAL", nullable: false),
                    Longitude = table.Column<double>(type: "REAL", nullable: false),
                    LastAdvert = table.Column<long>(type: "INTEGER", nullable: false),
                    LastModified = table.Column<long>(type: "INTEGER", nullable: false),
                    FirstHeard = table.Column<long>(type: "INTEGER", nullable: false),
                    LastHeard = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HeardNodes", x => x.PublicKey);
                });

            migrationBuilder.CreateIndex(
                name: "IX_HeardNodes_LastHeard",
                table: "HeardNodes",
                column: "LastHeard");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "HeardNodes");
        }
    }
}
