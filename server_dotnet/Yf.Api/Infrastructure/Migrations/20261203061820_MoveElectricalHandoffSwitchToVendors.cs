using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class MoveElectricalHandoffSwitchToVendors : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "allow_electrical_handoff",
                table: "outsource_types");

            migrationBuilder.AddColumn<bool>(
                name: "allow_electrical_handoff",
                table: "oem_companies",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "allow_electrical_handoff",
                table: "oem_companies");

            migrationBuilder.AddColumn<bool>(
                name: "allow_electrical_handoff",
                table: "outsource_types",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: true);
        }
    }
}
