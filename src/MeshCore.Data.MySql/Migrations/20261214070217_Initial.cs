using Microsoft.EntityFrameworkCore.Migrations;
using MySql.EntityFrameworkCore.Metadata;

#nullable disable

namespace MeshCore.Data.MySql.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterDatabase()
                .Annotation("MySQL:Charset", "utf8mb4");

            // Added by hand: every table below gets this as its default. utf8mb4 for emoji, and the binary collation so
            // text compares and sorts byte for byte, as on SQLite (docs/DATABASE-PLAN.md, section 3).
            migrationBuilder.Sql("ALTER DATABASE CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;");

            migrationBuilder.CreateTable(
                name: "BatteryReadings",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("MySQL:ValueGenerationStrategy", MySQLValueGenerationStrategy.IdentityColumn),
                    Node = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                    At = table.Column<long>(type: "bigint", nullable: false),
                    Millivolts = table.Column<int>(type: "int", nullable: true),
                    TemperatureC = table.Column<double>(type: "double", nullable: true),
                    Note = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BatteryReadings", x => x.Id);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "Channels",
                columns: table => new
                {
                    Index = table.Column<byte>(type: "tinyint unsigned", nullable: false),
                    Name = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: false),
                    UpdatedAt = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Channels", x => x.Index);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "Contacts",
                columns: table => new
                {
                    PublicKey = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                    KeyPrefix = table.Column<string>(type: "varchar(12)", maxLength: 12, nullable: false),
                    Name = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: false),
                    Type = table.Column<byte>(type: "tinyint unsigned", nullable: false),
                    Flags = table.Column<byte>(type: "tinyint unsigned", nullable: false),
                    OutPathLength = table.Column<byte>(type: "tinyint unsigned", nullable: false),
                    OutPath = table.Column<byte[]>(type: "longblob", nullable: false),
                    Latitude = table.Column<double>(type: "double", nullable: false),
                    Longitude = table.Column<double>(type: "double", nullable: false),
                    LastAdvert = table.Column<long>(type: "bigint", nullable: false),
                    LastModified = table.Column<long>(type: "bigint", nullable: false),
                    LastHeard = table.Column<long>(type: "bigint", nullable: true),
                    IsOnRadio = table.Column<bool>(type: "tinyint(1)", nullable: false),
                    IsMine = table.Column<bool>(type: "tinyint(1)", nullable: false),
                    FirstSeen = table.Column<long>(type: "bigint", nullable: false),
                    UpdatedAt = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Contacts", x => x.PublicKey);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "HeardNodes",
                columns: table => new
                {
                    PublicKey = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: false),
                    Type = table.Column<byte>(type: "tinyint unsigned", nullable: false),
                    Flags = table.Column<byte>(type: "tinyint unsigned", nullable: false),
                    OutPathLength = table.Column<byte>(type: "tinyint unsigned", nullable: false),
                    OutPath = table.Column<byte[]>(type: "longblob", nullable: false),
                    Latitude = table.Column<double>(type: "double", nullable: false),
                    Longitude = table.Column<double>(type: "double", nullable: false),
                    LastAdvert = table.Column<long>(type: "bigint", nullable: false),
                    LastModified = table.Column<long>(type: "bigint", nullable: false),
                    FirstHeard = table.Column<long>(type: "bigint", nullable: false),
                    LastHeard = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HeardNodes", x => x.PublicKey);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "Messages",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("MySQL:ValueGenerationStrategy", MySQLValueGenerationStrategy.IdentityColumn),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    Direction = table.Column<int>(type: "int", nullable: false),
                    ContactKeyPrefix = table.Column<string>(type: "varchar(12)", maxLength: 12, nullable: true),
                    ChannelIndex = table.Column<byte>(type: "tinyint unsigned", nullable: true),
                    SenderName = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: true),
                    Text = table.Column<string>(type: "varchar(512)", maxLength: 512, nullable: false),
                    TextType = table.Column<byte>(type: "tinyint unsigned", nullable: false),
                    SignerPrefix = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: true),
                    SenderTimestamp = table.Column<long>(type: "bigint", nullable: false),
                    ReceivedAt = table.Column<long>(type: "bigint", nullable: false),
                    Snr = table.Column<double>(type: "double", nullable: true),
                    Hops = table.Column<int>(type: "int", nullable: true),
                    Status = table.Column<int>(type: "int", nullable: false),
                    ExpectedAck = table.Column<uint>(type: "int unsigned", nullable: true),
                    AckDeadline = table.Column<long>(type: "bigint", nullable: true),
                    RoundTripMs = table.Column<int>(type: "int", nullable: true),
                    Flooded = table.Column<bool>(type: "tinyint(1)", nullable: true),
                    SentByUserId = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: true),
                    Error = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Messages", x => x.Id);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "ReadMarkers",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                    ConversationKey = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: false),
                    LastReadMessageId = table.Column<long>(type: "bigint", nullable: false),
                    IsMuted = table.Column<bool>(type: "tinyint(1)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReadMarkers", x => new { x.UserId, x.ConversationKey });
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "MessageRoutes",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("MySQL:ValueGenerationStrategy", MySQLValueGenerationStrategy.IdentityColumn),
                    MessageId = table.Column<long>(type: "bigint", nullable: false),
                    CopyNumber = table.Column<int>(type: "int", nullable: false),
                    ReceivedAt = table.Column<long>(type: "bigint", nullable: false),
                    Snr = table.Column<double>(type: "double", nullable: false),
                    Rssi = table.Column<int>(type: "int", nullable: false),
                    RouteType = table.Column<byte>(type: "tinyint unsigned", nullable: false),
                    PathLength = table.Column<byte>(type: "tinyint unsigned", nullable: false),
                    Path = table.Column<byte[]>(type: "varbinary(64)", maxLength: 64, nullable: false),
                    Exact = table.Column<bool>(type: "tinyint(1)", nullable: false)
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
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_BatteryReadings_At",
                table: "BatteryReadings",
                column: "At");

            migrationBuilder.CreateIndex(
                name: "IX_BatteryReadings_Node_At",
                table: "BatteryReadings",
                columns: new[] { "Node", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_Contacts_KeyPrefix",
                table: "Contacts",
                column: "KeyPrefix");

            migrationBuilder.CreateIndex(
                name: "IX_HeardNodes_LastHeard",
                table: "HeardNodes",
                column: "LastHeard");

            migrationBuilder.CreateIndex(
                name: "IX_MessageRoutes_MessageId_CopyNumber",
                table: "MessageRoutes",
                columns: new[] { "MessageId", "CopyNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessageRoutes_ReceivedAt",
                table: "MessageRoutes",
                column: "ReceivedAt");

            migrationBuilder.CreateIndex(
                name: "IX_Messages_ExpectedAck",
                table: "Messages",
                column: "ExpectedAck");

            migrationBuilder.CreateIndex(
                name: "IX_Messages_Kind_ChannelIndex_ReceivedAt",
                table: "Messages",
                columns: new[] { "Kind", "ChannelIndex", "ReceivedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Messages_Kind_ContactKeyPrefix_ReceivedAt",
                table: "Messages",
                columns: new[] { "Kind", "ContactKeyPrefix", "ReceivedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BatteryReadings");

            migrationBuilder.DropTable(
                name: "Channels");

            migrationBuilder.DropTable(
                name: "Contacts");

            migrationBuilder.DropTable(
                name: "HeardNodes");

            migrationBuilder.DropTable(
                name: "MessageRoutes");

            migrationBuilder.DropTable(
                name: "ReadMarkers");

            migrationBuilder.DropTable(
                name: "Messages");
        }
    }
}
