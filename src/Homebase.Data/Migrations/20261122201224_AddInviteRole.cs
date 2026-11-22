using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Homebase.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddInviteRole : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Role",
                table: "HouseholdInvites",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Adult");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Role",
                table: "HouseholdInvites");
        }
    }
}
