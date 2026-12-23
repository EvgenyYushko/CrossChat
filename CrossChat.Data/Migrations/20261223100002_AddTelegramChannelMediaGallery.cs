using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace CrossChat.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTelegramChannelMediaGallery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsAutoMediaEnabled",
                table: "TelegramChannelSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "ProcessAudios",
                table: "TelegramChannelSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "ProcessPhotos",
                table: "TelegramChannelSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "ProcessVideos",
                table: "TelegramChannelSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "TelegramChannelMediaCategories",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TelegramChannelSettingsId = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Description = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    IsDefault = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TelegramChannelMediaCategories", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TelegramChannelMediaCategories_TelegramChannelSettings_Tele~",
                        column: x => x.TelegramChannelSettingsId,
                        principalTable: "TelegramChannelSettings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TelegramChannelMediaItems",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TelegramChannelSettingsId = table.Column<int>(type: "integer", nullable: false),
                    CategoryId = table.Column<int>(type: "integer", nullable: false),
                    MediaType = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    GoogleDriveFileId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    FileName = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    MimeType = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    FileSizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    ThumbnailBase64 = table.Column<string>(type: "text", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TelegramChannelMediaItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TelegramChannelMediaItems_TelegramChannelMediaCategories_Ca~",
                        column: x => x.CategoryId,
                        principalTable: "TelegramChannelMediaCategories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TelegramChannelSentMedias",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ConversationId = table.Column<int>(type: "integer", nullable: false),
                    MediaItemId = table.Column<int>(type: "integer", nullable: false),
                    SentAtUtc = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TelegramChannelSentMedias", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TelegramChannelSentMedias_InboxConversations_ConversationId",
                        column: x => x.ConversationId,
                        principalTable: "InboxConversations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_TelegramChannelSentMedias_TelegramChannelMediaItems_MediaIt~",
                        column: x => x.MediaItemId,
                        principalTable: "TelegramChannelMediaItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TelegramChannelMediaCategories_TelegramChannelSettingsId",
                table: "TelegramChannelMediaCategories",
                column: "TelegramChannelSettingsId");

            migrationBuilder.CreateIndex(
                name: "IX_TelegramChannelMediaItems_CategoryId",
                table: "TelegramChannelMediaItems",
                column: "CategoryId");

            migrationBuilder.CreateIndex(
                name: "IX_TelegramChannelMediaItems_TelegramChannelSettingsId_Categor~",
                table: "TelegramChannelMediaItems",
                columns: new[] { "TelegramChannelSettingsId", "CategoryId" });

            migrationBuilder.CreateIndex(
                name: "IX_TelegramChannelSentMedias_ConversationId_MediaItemId",
                table: "TelegramChannelSentMedias",
                columns: new[] { "ConversationId", "MediaItemId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TelegramChannelSentMedias_MediaItemId",
                table: "TelegramChannelSentMedias",
                column: "MediaItemId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TelegramChannelSentMedias");

            migrationBuilder.DropTable(
                name: "TelegramChannelMediaItems");

            migrationBuilder.DropTable(
                name: "TelegramChannelMediaCategories");

            migrationBuilder.DropColumn(
                name: "IsAutoMediaEnabled",
                table: "TelegramChannelSettings");

            migrationBuilder.DropColumn(
                name: "ProcessAudios",
                table: "TelegramChannelSettings");

            migrationBuilder.DropColumn(
                name: "ProcessPhotos",
                table: "TelegramChannelSettings");

            migrationBuilder.DropColumn(
                name: "ProcessVideos",
                table: "TelegramChannelSettings");
        }
    }
}
