using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Homebase.Data.Migrations
{
    /// <inheritdoc />
    public partial class SeparateFeedLinkKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "GapsCalendarTokenHash",
                table: "HouseholdMemberships",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GapsWidgetTokenHash",
                table: "HouseholdMemberships",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_HouseholdMemberships_GapsCalendarTokenHash",
                table: "HouseholdMemberships",
                column: "GapsCalendarTokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_HouseholdMemberships_GapsWidgetTokenHash",
                table: "HouseholdMemberships",
                column: "GapsWidgetTokenHash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_HouseholdMemberships_GapsCalendarTokenHash",
                table: "HouseholdMemberships");

            migrationBuilder.DropIndex(
                name: "IX_HouseholdMemberships_GapsWidgetTokenHash",
                table: "HouseholdMemberships");

            migrationBuilder.DropColumn(
                name: "GapsCalendarTokenHash",
                table: "HouseholdMemberships");

            migrationBuilder.DropColumn(
                name: "GapsWidgetTokenHash",
                table: "HouseholdMemberships");
        }
    }
}
