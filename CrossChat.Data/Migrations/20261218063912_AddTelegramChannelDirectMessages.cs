using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CrossChat.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTelegramChannelDirectMessages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "DirectMessagesChatId",
                table: "TelegramChannelSettings",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DirectMessagesPrompt",
                table: "TelegramChannelSettings",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "IsDirectMessagesEnabled",
                table: "TelegramChannelSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DirectMessagesChatId",
                table: "TelegramChannelSettings");

            migrationBuilder.DropColumn(
                name: "DirectMessagesPrompt",
                table: "TelegramChannelSettings");

            migrationBuilder.DropColumn(
                name: "IsDirectMessagesEnabled",
                table: "TelegramChannelSettings");
        }
    }
}
