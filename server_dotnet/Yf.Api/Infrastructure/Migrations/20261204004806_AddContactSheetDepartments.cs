using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddContactSheetDepartments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<ulong>(
                name: "department_id",
                table: "outsource_vendor_contact_rows",
                type: "bigint unsigned",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "outsource_contact_departments",
                columns: table => new
                {
                    id = table.Column<ulong>(type: "bigint unsigned", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    vendor_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    name = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    sort_no = table.Column<int>(type: "int", nullable: false),
                    internal_title = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    vendor_title = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    header_note = table.Column<string>(type: "text", nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    vendor_header_note = table.Column<string>(type: "text", nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    version = table.Column<uint>(type: "int unsigned", nullable: false, defaultValue: 1u)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outsource_contact_departments", x => x.id);
                    table.ForeignKey(
                        name: "fk_ocd_vendor",
                        column: x => x.vendor_id,
                        principalTable: "oem_companies",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateTable(
                name: "outsource_contact_columns",
                columns: table => new
                {
                    id = table.Column<ulong>(type: "bigint unsigned", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    department_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    side = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    name = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    kind = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    sort_no = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outsource_contact_columns", x => x.id);
                    table.ForeignKey(
                        name: "fk_occ_department",
                        column: x => x.department_id,
                        principalTable: "outsource_contact_departments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateTable(
                name: "outsource_contact_cells",
                columns: table => new
                {
                    row_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    column_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false, collation: "utf8mb4_unicode_ci")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    merge_up = table.Column<int>(type: "int", nullable: false, defaultValue: 0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outsource_contact_cells", x => new { x.row_id, x.column_id });
                    table.ForeignKey(
                        name: "fk_ocell_column",
                        column: x => x.column_id,
                        principalTable: "outsource_contact_columns",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_ocell_row",
                        column: x => x.row_id,
                        principalTable: "outsource_vendor_contact_rows",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateIndex(
                name: "IX_outsource_vendor_contact_rows_department_id",
                table: "outsource_vendor_contact_rows",
                column: "department_id");

            migrationBuilder.CreateIndex(
                name: "IX_outsource_contact_cells_column_id",
                table: "outsource_contact_cells",
                column: "column_id");

            migrationBuilder.CreateIndex(
                name: "ux_occ_dept_side_name",
                table: "outsource_contact_columns",
                columns: new[] { "department_id", "side", "name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_ocd_vendor_name",
                table: "outsource_contact_departments",
                columns: new[] { "vendor_id", "name" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_ovcr_department",
                table: "outsource_vendor_contact_rows",
                column: "department_id",
                principalTable: "outsource_contact_departments",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            // Vendors that already have rows, or a header note, get one 电控 department.
            // A vendor with neither stays empty so the first read can create 电控 itself.
            // 内部备注 is not copied: it is not a column anymore.
            migrationBuilder.Sql("""
                INSERT INTO outsource_contact_departments
                  (vendor_id, name, sort_no, internal_title, vendor_title, header_note, vendor_header_note, version)
                SELECT src.vendor_id, '电控', 10, '迅得研发窗口', LEFT(CONCAT(c.name, '窗口'), 64),
                       COALESCE(s.header_note, ''), COALESCE(s.vendor_header_note, ''), 1
                FROM (
                  SELECT vendor_id FROM outsource_vendor_contact_rows
                  UNION
                  SELECT vendor_id FROM outsource_vendor_contact_sheets
                  WHERE CHAR_LENGTH(TRIM(header_note)) > 0 OR CHAR_LENGTH(TRIM(vendor_header_note)) > 0
                ) src
                JOIN oem_companies c ON c.id = src.vendor_id
                LEFT JOIN outsource_vendor_contact_sheets s ON s.vendor_id = src.vendor_id;

                INSERT INTO outsource_contact_columns (department_id, side, name, kind, sort_no)
                SELECT d.id, spec.side, spec.name, spec.kind, spec.sort_no
                FROM outsource_contact_departments d
                JOIN (
                  SELECT 'INTERNAL' AS side, '项目' AS name, 'project' AS kind, 10 AS sort_no
                  UNION ALL SELECT 'INTERNAL', '窗口', 'people', 20
                  UNION ALL SELECT 'INTERNAL', '主管', 'people', 30
                  UNION ALL SELECT 'INTERNAL', '群聊名', 'text', 40
                  UNION ALL SELECT 'INTERNAL', '串接工作', 'text', 50
                  UNION ALL SELECT 'VENDOR', '厂商项目名', 'vendorProject', 10
                  UNION ALL SELECT 'VENDOR', '窗口', 'people', 20
                  UNION ALL SELECT 'VENDOR', '主管', 'people', 30
                  UNION ALL SELECT 'VENDOR', '备注', 'text', 40
                ) spec;

                UPDATE outsource_vendor_contact_rows r
                JOIN outsource_contact_departments d ON d.vendor_id = r.vendor_id AND d.name = '电控'
                SET r.department_id = d.id;

                INSERT INTO outsource_contact_cells (row_id, column_id, text, merge_up)
                SELECT r.id, c.id, r.project, IF(r.merge_up & 1, 1, 0)
                FROM outsource_vendor_contact_rows r
                JOIN outsource_contact_columns c ON c.department_id = r.department_id AND c.side = 'INTERNAL' AND c.kind = 'project'
                UNION ALL
                SELECT r.id, c.id, r.internal_window, IF(r.merge_up & 2, 1, 0)
                FROM outsource_vendor_contact_rows r
                JOIN outsource_contact_columns c ON c.department_id = r.department_id AND c.side = 'INTERNAL' AND c.name = '窗口'
                UNION ALL
                SELECT r.id, c.id, r.internal_manager, IF(r.merge_up & 4, 1, 0)
                FROM outsource_vendor_contact_rows r
                JOIN outsource_contact_columns c ON c.department_id = r.department_id AND c.side = 'INTERNAL' AND c.name = '主管'
                UNION ALL
                SELECT r.id, c.id, r.group_chat, IF(r.merge_up & 8, 1, 0)
                FROM outsource_vendor_contact_rows r
                JOIN outsource_contact_columns c ON c.department_id = r.department_id AND c.side = 'INTERNAL' AND c.name = '群聊名'
                UNION ALL
                SELECT r.id, c.id, r.handoff, IF(r.merge_up & 512, 1, 0)
                FROM outsource_vendor_contact_rows r
                JOIN outsource_contact_columns c ON c.department_id = r.department_id AND c.side = 'INTERNAL' AND c.name = '串接工作'
                UNION ALL
                SELECT r.id, c.id, r.vendor_project, IF(r.merge_up & 256, 1, 0)
                FROM outsource_vendor_contact_rows r
                JOIN outsource_contact_columns c ON c.department_id = r.department_id AND c.side = 'VENDOR' AND c.kind = 'vendorProject'
                UNION ALL
                SELECT r.id, c.id, r.vendor_window, IF(r.merge_up & 16, 1, 0)
                FROM outsource_vendor_contact_rows r
                JOIN outsource_contact_columns c ON c.department_id = r.department_id AND c.side = 'VENDOR' AND c.name = '窗口'
                UNION ALL
                SELECT r.id, c.id, r.vendor_manager, IF(r.merge_up & 32, 1, 0)
                FROM outsource_vendor_contact_rows r
                JOIN outsource_contact_columns c ON c.department_id = r.department_id AND c.side = 'VENDOR' AND c.name = '主管'
                UNION ALL
                SELECT r.id, c.id, r.remark, IF(r.merge_up & 64, 1, 0)
                FROM outsource_vendor_contact_rows r
                JOIN outsource_contact_columns c ON c.department_id = r.department_id AND c.side = 'VENDOR' AND c.name = '备注';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The fixed text columns are still on the row, so a plain drop loses nothing
            // while every department is still the migrated 电控 with the standard nine columns.
            // Anything added or renamed after that has no place to go back to.
            migrationBuilder.Sql("""
                UPDATE outsource_contact_departments d
                JOIN (
                  SELECT d2.id AS department_id
                  FROM outsource_contact_departments d2
                  LEFT JOIN (
                    SELECT department_id, COUNT(*) AS n
                    FROM outsource_contact_columns
                    WHERE (side, name, kind) IN (
                      ('INTERNAL', '项目', 'project'),
                      ('INTERNAL', '窗口', 'people'),
                      ('INTERNAL', '主管', 'people'),
                      ('INTERNAL', '群聊名', 'text'),
                      ('INTERNAL', '串接工作', 'text'),
                      ('VENDOR', '厂商项目名', 'vendorProject'),
                      ('VENDOR', '窗口', 'people'),
                      ('VENDOR', '主管', 'people'),
                      ('VENDOR', '备注', 'text')
                    )
                    GROUP BY department_id
                  ) ok ON ok.department_id = d2.id AND ok.n = 9
                  LEFT JOIN (
                    SELECT department_id, COUNT(*) AS n
                    FROM outsource_contact_columns
                    GROUP BY department_id
                  ) allc ON allc.department_id = d2.id
                  WHERE ok.department_id IS NULL OR allc.n <> 9
                  UNION
                  SELECT d3.id
                  FROM outsource_contact_departments d3
                  JOIN outsource_contact_departments sib ON sib.vendor_id = d3.vendor_id AND sib.id <> d3.id
                ) bad ON bad.department_id = d.id
                SET d.vendor_id = 0;
                """);

            migrationBuilder.DropForeignKey(
                name: "fk_ovcr_department",
                table: "outsource_vendor_contact_rows");

            migrationBuilder.DropTable(
                name: "outsource_contact_cells");

            migrationBuilder.DropTable(
                name: "outsource_contact_columns");

            migrationBuilder.DropTable(
                name: "outsource_contact_departments");

            migrationBuilder.DropIndex(
                name: "IX_outsource_vendor_contact_rows_department_id",
                table: "outsource_vendor_contact_rows");

            migrationBuilder.DropColumn(
                name: "department_id",
                table: "outsource_vendor_contact_rows");
        }
    }
}
