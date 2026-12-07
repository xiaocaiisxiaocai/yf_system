using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOutsourceNotifyOnChangeAndImportHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "notify_on_change",
                table: "outsource_fields",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            // Keep today's behaviour for the two columns that matter most: a cancelled/paused item and a moved vendor still need a notice.
            // Every other column starts unmarked and is switched on from the field settings page.
            migrationBuilder.Sql("UPDATE outsource_fields SET notify_on_change = 1 WHERE built_in = 1 AND field_key IN ('status', 'vendor');");

            // Work orders imported before the import wrote its own history line get one at their creation time (importer and
            // import time). Only history rows are inserted; item fields and send status are untouched.
            migrationBuilder.Sql("""
                INSERT INTO outsource_item_changes(item_id, field, old_value, new_value, source, actor_user_id, changed_at)
                SELECT i.id, 'imported', NULL, '新增工令', 'IMPORT', i.created_by, i.created_at
                FROM outsource_items AS i
                WHERE NOT EXISTS (SELECT 1 FROM outsource_item_changes AS c WHERE c.item_id = i.id AND c.source = 'IMPORT');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The added import history lines are ordinary history and are kept.
            migrationBuilder.DropColumn(
                name: "notify_on_change",
                table: "outsource_fields");
        }
    }
}
