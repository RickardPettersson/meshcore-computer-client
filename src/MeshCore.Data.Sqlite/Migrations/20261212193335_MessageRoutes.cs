using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeshCore.Data.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class MessageRoutes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MessageRoutes",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    MessageId = table.Column<long>(type: "INTEGER", nullable: false),
                    CopyNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    ReceivedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    Snr = table.Column<double>(type: "REAL", nullable: false),
                    Rssi = table.Column<int>(type: "INTEGER", nullable: false),
                    RouteType = table.Column<byte>(type: "INTEGER", nullable: false),
                    PathLength = table.Column<byte>(type: "INTEGER", nullable: false),
                    Path = table.Column<byte[]>(type: "BLOB", maxLength: 64, nullable: false),
                    Exact = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessageRoutes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MessageRoutes_Messages_MessageId",
                        column: x => x.MessageId,
                        principalTable: "Messages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MessageRoutes_MessageId_CopyNumber",
                table: "MessageRoutes",
                columns: new[] { "MessageId", "CopyNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessageRoutes_ReceivedAt",
                table: "MessageRoutes",
                column: "ReceivedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MessageRoutes");
        }
    }
}
