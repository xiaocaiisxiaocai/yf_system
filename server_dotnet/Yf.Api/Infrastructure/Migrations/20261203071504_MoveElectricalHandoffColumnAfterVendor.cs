using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class MoveElectricalHandoffColumnAfterVendor : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The column is no longer pinned on the left; it sits right after 外发厂商 (a movable column from now on).
            migrationBuilder.Sql("""
                UPDATE outsource_fields AS handoff
                JOIN outsource_fields AS vendor ON vendor.field_key = 'vendor'
                SET handoff.sort_no = vendor.sort_no + 5
                WHERE handoff.field_key = 'electricalHandoff' AND handoff.built_in = 1;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE outsource_fields AS handoff
                JOIN outsource_fields AS status ON status.field_key = 'status'
                SET handoff.sort_no = status.sort_no + 5
                WHERE handoff.field_key = 'electricalHandoff' AND handoff.built_in = 1;
                """);
        }
    }
}
