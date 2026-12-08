using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations
{
    /// <summary>
    /// One-time data alignment: every open work order whose 最新交期 still differs from the IPMS 客户交期 recorded at its last
    /// sync (dates purchasing had edited by hand before IPMS changes started to move 最新交期) takes the IPMS date.
    /// 原始交期 is untouched, each change lands in the item history, and an already mailed item turns 待通知 when the
    /// 最新交期 column is set to notify on change. No schema change; <c>Down</c> does not restore the old dates.
    /// </summary>
    public partial class AlignOutsourceLatestDueDateToIpms : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // History first: it reads the dates the update below overwrites.
            migrationBuilder.Sql(@"
INSERT INTO outsource_item_changes (item_id, field, old_value, new_value, source, changed_at)
SELECT i.id, 'latestDueDate', DATE_FORMAT(i.latest_due_date, '%Y-%m-%d'), DATE_FORMAT(i.ipms_due_date, '%Y-%m-%d'), 'IPMS_SCHEDULED', CURRENT_TIMESTAMP(3)
FROM outsource_items i
WHERE i.closed_at IS NULL AND i.ipms_due_date IS NOT NULL AND (i.latest_due_date IS NULL OR i.latest_due_date <> i.ipms_due_date);");
            migrationBuilder.Sql(@"
UPDATE outsource_items i
SET i.send_status = CASE
        WHEN i.send_status = 'SENT' AND EXISTS (SELECT 1 FROM outsource_fields f WHERE f.field_key = 'latestDueDate' AND f.status = 'ACTIVE' AND f.notify_on_change = 1)
            THEN 'PENDING_NOTICE' ELSE i.send_status END,
    i.latest_due_date = i.ipms_due_date,
    i.updated_at = CURRENT_TIMESTAMP(3)
WHERE i.closed_at IS NULL AND i.ipms_due_date IS NOT NULL AND (i.latest_due_date IS NULL OR i.latest_due_date <> i.ipms_due_date);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
