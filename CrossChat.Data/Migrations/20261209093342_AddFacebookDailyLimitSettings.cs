using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CrossChat.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddFacebookDailyLimitSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DailyLimitPrompt",
                table: "FacebookSettings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MaxAnswerMessagesCount",
                table: "FacebookSettings",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DailyLimitPrompt",
                table: "FacebookSettings");

            migrationBuilder.DropColumn(
                name: "MaxAnswerMessagesCount",
                table: "FacebookSettings");
        }
    }
}
