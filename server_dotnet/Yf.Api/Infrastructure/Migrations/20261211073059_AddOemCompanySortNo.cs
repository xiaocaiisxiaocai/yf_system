using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOemCompanySortNo : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "sort_no",
                table: "oem_companies",
                type: "int",
                nullable: false,
                defaultValue: 0);
            // Start from today's order (by name), numbered 1..n, so every list looks the same until someone reorders.
            migrationBuilder.Sql("""
                UPDATE oem_companies c
                JOIN (SELECT a.id, COUNT(*) AS seq FROM oem_companies a
                      JOIN oem_companies b ON b.name < a.name OR (b.name = a.name AND b.id <= a.id)
                      GROUP BY a.id) o ON o.id = c.id
                SET c.sort_no = o.seq;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "sort_no",
                table: "oem_companies");
        }
    }
}
