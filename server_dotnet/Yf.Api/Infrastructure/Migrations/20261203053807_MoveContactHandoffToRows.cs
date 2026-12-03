using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class MoveContactHandoffToRows : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "handoff",
                table: "outsource_vendor_contact_rows",
                type: "text",
                nullable: false,
                collation: "utf8mb4_unicode_ci")
                .Annotation("MySql:CharSet", "utf8mb4");

            // The sheet-wide 串接工作 becomes each row's own text: every row of a vendor takes it, and every row after the
            // first is marked merged (bit 512) so the grid still shows one merged cell until somebody edits a row.
            migrationBuilder.Sql(
                "UPDATE outsource_vendor_contact_rows r JOIN outsource_vendor_contact_sheets s ON s.vendor_id = r.vendor_id " +
                "SET r.handoff = s.handoff_text WHERE s.handoff_text <> ''");
            migrationBuilder.Sql(
                "UPDATE outsource_vendor_contact_rows r SET r.merge_up = r.merge_up | 512 " +
                "WHERE r.handoff <> '' AND r.id NOT IN (" +
                "SELECT first_id FROM (SELECT (SELECT y.id FROM outsource_vendor_contact_rows y WHERE y.vendor_id = x.vendor_id " +
                "ORDER BY y.sort_no, y.id LIMIT 1) AS first_id FROM outsource_vendor_contact_rows x GROUP BY x.vendor_id) f)");

            migrationBuilder.DropColumn(
                name: "handoff_text",
                table: "outsource_vendor_contact_sheets");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "handoff_text",
                table: "outsource_vendor_contact_sheets",
                type: "text",
                nullable: false,
                collation: "utf8mb4_unicode_ci")
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.Sql(
                "UPDATE outsource_vendor_contact_sheets s SET s.handoff_text = COALESCE((SELECT y.handoff FROM outsource_vendor_contact_rows y " +
                "WHERE y.vendor_id = s.vendor_id AND y.handoff <> '' ORDER BY y.sort_no, y.id LIMIT 1), '')");

            migrationBuilder.DropColumn(
                name: "handoff",
                table: "outsource_vendor_contact_rows");
        }
    }
}
