using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CrossChat.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTgChannelStagePromptsAndLimits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DailyLimitPrompt",
                table: "TelegramChannelSettings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DirectMessagesPromptStage2",
                table: "TelegramChannelSettings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DirectMessagesPromptStage3",
                table: "TelegramChannelSettings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DirectMessagesStage2After",
                table: "TelegramChannelSettings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "DirectMessagesStage3After",
                table: "TelegramChannelSettings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "MaxAnswerMessagesCount",
                table: "TelegramChannelSettings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "TotalMessagesCount",
                table: "InboxConversations",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DailyLimitPrompt",
                table: "TelegramChannelSettings");

            migrationBuilder.DropColumn(
                name: "DirectMessagesPromptStage2",
                table: "TelegramChannelSettings");

            migrationBuilder.DropColumn(
                name: "DirectMessagesPromptStage3",
                table: "TelegramChannelSettings");

            migrationBuilder.DropColumn(
                name: "DirectMessagesStage2After",
                table: "TelegramChannelSettings");

            migrationBuilder.DropColumn(
                name: "DirectMessagesStage3After",
                table: "TelegramChannelSettings");

            migrationBuilder.DropColumn(
                name: "MaxAnswerMessagesCount",
                table: "TelegramChannelSettings");

            migrationBuilder.DropColumn(
                name: "TotalMessagesCount",
                table: "InboxConversations");
        }
    }
}
