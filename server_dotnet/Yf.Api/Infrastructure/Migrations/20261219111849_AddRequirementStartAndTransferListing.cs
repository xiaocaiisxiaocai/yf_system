using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Yf.Api.Infrastructure.Migrations;

/// <summary>
/// Large-history list reads (2026-12-19): stores two values the lists used to recompute from every related row on each
/// request. <c>projects.requirement_started_at</c> replaces the per-row scans of a project's files and messages in
/// the project list; <c>oem_transfers.files_purged</c> and the generated <c>listed_at</c> (indexed together) replace
/// the transfer list's test of every historical transfer's files and its unindexed sort expression. Both are backfilled
/// with the exact rules the reads used, and neither backfill moves <c>projects.updated_at</c>, the project edit
/// form's concurrency baseline.
/// </summary>
[DbContext(typeof(YfDbContext))]
[Migration("20261219111849_AddRequirementStartAndTransferListing")]
public sealed class AddRequirementStartAndTransferListing : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "requirement_started_at",
            table: "projects",
            type: "datetime(3)",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "files_purged",
            table: "oem_transfers",
            type: "tinyint(1)",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<DateTime>(
                name: "listed_at",
                table: "oem_transfers",
                type: "datetime(3)",
                nullable: false,
                computedColumnSql: "COALESCE(`sent_at`,`created_at`)",
                stored: true)
            .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.ComputedColumn);

        // Requirement start: the first file or message an internal account put on the project, withdrawn or deleted
        // ones included; files carried over by a project copy (file_copy_refs targets) do not count.
        migrationBuilder.Sql("""
            UPDATE projects p
            JOIN (SELECT f.project_id, MIN(f.created_at) AS started_at
                  FROM files f
                  WHERE f.direction='C2S'
                    AND NOT EXISTS (SELECT 1 FROM file_copy_refs r WHERE r.target_file_id=f.id)
                  GROUP BY f.project_id) s ON s.project_id=p.id
            SET p.requirement_started_at=s.started_at, p.updated_at=p.updated_at;

            UPDATE projects p
            JOIN (SELECT m.project_id, MIN(m.created_at) AS started_at
                  FROM messages m
                  JOIN users u ON u.id=m.sender_id
                  WHERE u.supplier_id IS NULL
                  GROUP BY m.project_id) s ON s.project_id=p.id
            SET p.requirement_started_at=CASE
                    WHEN p.requirement_started_at IS NULL OR s.started_at<p.requirement_started_at THEN s.started_at
                    ELSE p.requirement_started_at END,
                p.updated_at=p.updated_at;
            """);

        // History tab: at least one counted file, and every counted file PURGED (removed draft files never count).
        migrationBuilder.Sql("""
            UPDATE oem_transfers t
            SET t.files_purged=1
            WHERE EXISTS (SELECT 1 FROM oem_transfer_files f
                          WHERE f.transfer_id=t.id AND (f.purge_reason IS NULL OR f.purge_reason<>'FILE_REMOVED')
                            AND f.payload_status='PURGED')
              AND NOT EXISTS (SELECT 1 FROM oem_transfer_files f
                              WHERE f.transfer_id=t.id AND (f.purge_reason IS NULL OR f.purge_reason<>'FILE_REMOVED')
                                AND f.payload_status<>'PURGED');
            """);

        migrationBuilder.CreateIndex(
            name: "idx_oem_transfers_listing",
            table: "oem_transfers",
            columns: ["files_purged", "listed_at", "id"]);
    }

    // The stored values are derived; rolling back drops them and an upgrade backfills them again.
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "idx_oem_transfers_listing", table: "oem_transfers");
        migrationBuilder.DropColumn(name: "listed_at", table: "oem_transfers");
        migrationBuilder.DropColumn(name: "files_purged", table: "oem_transfers");
        migrationBuilder.DropColumn(name: "requirement_started_at", table: "projects");
    }
}
