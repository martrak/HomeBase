using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Homebase.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCalendarFeedToken : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CalendarFeedTokenHash",
                table: "HouseholdMemberships",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_HouseholdMemberships_CalendarFeedTokenHash",
                table: "HouseholdMemberships",
                column: "CalendarFeedTokenHash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_HouseholdMemberships_CalendarFeedTokenHash",
                table: "HouseholdMemberships");

            migrationBuilder.DropColumn(
                name: "CalendarFeedTokenHash",
                table: "HouseholdMemberships");
        }
    }
}
