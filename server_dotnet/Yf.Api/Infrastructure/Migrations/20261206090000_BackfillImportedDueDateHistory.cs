using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class BackfillImportedDueDateHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Items created by an Excel import before the import wrote history can have a latest due date that differs from the
            // original with no record of it. Add the missing 最新交期 change (importer and import time); items that already
            // have any due-date history are left alone, so nothing is added twice. Only history rows are inserted.
            migrationBuilder.Sql("""
                INSERT INTO outsource_item_changes(item_id, field, old_value, new_value, source, actor_user_id, changed_at)
                SELECT i.id, 'latestDueDate', DATE_FORMAT(i.original_due_date, '%Y-%m-%d'), DATE_FORMAT(i.latest_due_date, '%Y-%m-%d'),
                       'EDIT', i.created_by, i.created_at
                FROM outsource_items AS i
                WHERE i.latest_due_date IS NOT NULL
                  AND NOT (i.latest_due_date <=> i.original_due_date)
                  AND NOT EXISTS (
                      SELECT 1 FROM outsource_item_changes AS c
                      WHERE c.item_id = i.id AND c.field IN ('latestDueDate', 'originalDueDate'));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The added rows are ordinary history and cannot be told apart from later ones; keeping them is harmless.
        }
    }
}
